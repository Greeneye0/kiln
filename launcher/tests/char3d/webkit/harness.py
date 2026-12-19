#!/usr/bin/env python3
# SPDX-License-Identifier: MIT
"""The character view in WebKitGTK (WebKit2 4.1, the launcher's Linux webview): one window on the display run.sh made
(a headless compositor or Xvfb, never the user's desktop) loading harness.html from a server of its own on 127.0.0.1,
which also serves the art and draws.json and takes what the page writes back (JSON, pictures, process memory marks).
PC only: the art is the real extracted client art; it and the pictures stay on the PC.

  harness.py --bundle DIR --art DIR --draws FILE --out DIR --tag NAME --mode auto|fallback|probe [--presets 1-25] [--timeout S]
             [--tiles DIR]   the game's preset tiles (<id>.webp), served at /tiles/: the page scores its pictures against them
"""
import argparse, json, os, struct, sys, threading, time, urllib.parse, zlib
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer

import gi
gi.require_version('Gtk', '3.0')
gi.require_version('WebKit2', '4.1')
from gi.repository import GLib, Gtk, WebKit2  # noqa: E402

TYPES = {'.html': 'text/html', '.js': 'text/javascript', '.json': 'application/json', '.webp': 'image/webp', '.png': 'image/png'}


def png(path, w, h, rgba_bottom_up):
    """RGBA rows bottom first (WebGL readPixels) -> a PNG file, top row first."""
    stride = w * 4
    raw = bytearray()
    for y in range(h - 1, -1, -1):
        raw.append(0)
        raw += rgba_bottom_up[y * stride:(y + 1) * stride]
    def chunk(t, d):
        return struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t + d) & 0xffffffff)
    with open(path, 'wb') as f:
        f.write(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 6, 0, 0, 0)) + chunk(b'IDAT', zlib.compress(bytes(raw), 6)) + chunk(b'IEND', b''))


def webkit_processes():
    """{pid: (name, rss kB)} of this process's descendants (the web, GPU and network processes)."""
    kids = {}
    for p in os.listdir('/proc'):
        if not p.isdigit():
            continue
        try:
            with open(f'/proc/{p}/stat') as f:
                st = f.read()
            ppid = int(st[st.rindex(')') + 2:].split()[1])
            kids.setdefault(ppid, []).append(int(p))
        except (OSError, ValueError):
            pass
    out, todo = {}, [os.getpid()]
    while todo:
        q = todo.pop()
        for c in kids.get(q, []):
            todo.append(c)
            try:
                name, rss = '?', 0
                with open(f'/proc/{c}/status') as f:
                    for line in f:
                        if line.startswith('Name:'):
                            name = line.split()[1]
                        elif line.startswith('VmRSS:'):
                            rss = int(line.split()[1])
                out[c] = (name, rss)
            except OSError:
                pass
    with open('/proc/self/status') as f:
        out[os.getpid()] = ('ui (python)', next(int(l.split()[1]) for l in f if l.startswith('VmRSS:')))
    return out


DRIVERS = ('libnvidia-eglcore', 'libnvidia-glcore', 'radeonsi', 'libgallium', 'swrast', 'llvmpipe', 'zink', 'libvulkan_radeon', 'libEGL_nvidia', 'libEGL_mesa')


def gpu_of(pid):
    """The GPU a process draws with: the DRM nodes it holds open and the GL drivers it has mapped (WebKit masks the WebGL
    renderer's name: it answers "Apple GPU")."""
    dri, libs = set(), set()
    try:
        for fd in os.listdir(f'/proc/{pid}/fd'):
            try:
                t = os.readlink(f'/proc/{pid}/fd/{fd}')
            except OSError:
                continue
            if t.startswith('/dev/dri/'):
                dri.add(t)
        with open(f'/proc/{pid}/maps') as f:
            for line in f:
                for d in DRIVERS:
                    if d in line:
                        libs.add(os.path.basename(line.split()[-1]))
    except OSError:
        pass
    return {'dri': sorted(dri), 'libs': sorted(libs)}


def main():
    ap = argparse.ArgumentParser()
    for k in ('bundle', 'art', 'draws', 'out', 'tag'):
        ap.add_argument('--' + k, required=True)
    ap.add_argument('--mode', default='auto', choices=('auto', 'fallback', 'probe'))
    ap.add_argument('--presets', default='1-25')
    ap.add_argument('--timeout', type=float, default=900)
    ap.add_argument('--tiles', default='')
    a = ap.parse_args()
    bundle, art, out = (os.path.realpath(x) for x in (a.bundle, a.art, a.out))
    tiles = os.path.realpath(a.tiles) if a.tiles else ''
    os.makedirs(out, exist_ok=True)
    state = {'done': None, 'marks': [], 'log': []}

    class H(BaseHTTPRequestHandler):
        def log_message(self, *_):
            pass

        def send(self, code, body=b'', ctype='text/plain'):
            self.send_response(code)
            self.send_header('Content-Type', ctype)
            self.send_header('Content-Length', str(len(body)))
            self.end_headers()
            self.wfile.write(body)

        def do_GET(self):
            u = urllib.parse.urlparse(self.path)
            path = urllib.parse.unquote(u.path)
            if path == '/draws.json':
                root, rel = os.path.dirname(os.path.realpath(a.draws)), os.path.basename(a.draws)
            elif path.startswith('/art/'):
                root, rel = art, path[len('/art/'):]
            elif path.startswith('/tiles/') and tiles:
                root, rel = tiles, path[len('/tiles/'):]
            else:
                root, rel = bundle, path.lstrip('/') or 'harness.html'
            f = os.path.realpath(os.path.join(root, rel))
            if not (f == root or f.startswith(root + os.sep)) or not os.path.isfile(f):
                return self.send(404)
            with open(f, 'rb') as fh:
                self.send(200, fh.read(), TYPES.get(os.path.splitext(f)[1], 'application/octet-stream'))

        def do_POST(self):
            u = urllib.parse.urlparse(self.path)
            q = urllib.parse.parse_qs(u.query)
            body = self.rfile.read(int(self.headers.get('Content-Length') or 0))
            name = os.path.basename(urllib.parse.unquote(u.path))
            if u.path.startswith('/result/'):
                open(os.path.join(out, name), 'wb').write(body)
            elif u.path.startswith('/png/'):
                png(os.path.join(out, name), int(q['w'][0]), int(q['h'][0]), body)
            elif u.path == '/mark':
                procs = webkit_processes()
                mark = {'label': q.get('label', [''])[0], 't': round(time.time() - t0, 2),
                        'rssKB': {f'{n}:{p}': r for p, (n, r) in sorted(procs.items())}, 'totalKB': sum(r for _, r in procs.values())}
                if not state['marks']:  # once: which GPU WebKit's processes draw with
                    mark['gpu'] = {f'{n}:{p}': gpu_of(p) for p, (n, _) in sorted(procs.items()) if n.startswith('WebKit')}
                    print(f'[{a.tag}] gpu {json.dumps(mark["gpu"])}', flush=True)
                state['marks'].append(mark)
            elif u.path == '/log':
                line = body.decode(errors='replace')
                state['log'].append(line)
                print(f'[{a.tag}] {line}', flush=True)
            elif u.path == '/done':
                state['done'] = json.loads(body or b'{}')
            self.send(200)

    srv = ThreadingHTTPServer(('127.0.0.1', 0), H)
    threading.Thread(target=srv.serve_forever, daemon=True).start()
    t0 = time.time()

    win = Gtk.Window()
    win.set_default_size(1200, 1000)
    view = WebKit2.WebView()
    s = view.get_settings()
    s.set_enable_webgl(True)
    s.set_hardware_acceleration_policy(WebKit2.HardwareAccelerationPolicy.ALWAYS)
    s.set_enable_write_console_messages_to_stdout(True)
    win.add(view)
    win.show_all()

    def crashed(*_):
        state['done'] = {'error': 'the web process crashed'}
        return False
    view.connect('web-process-terminated', crashed)
    url = f'http://127.0.0.1:{srv.server_address[1]}/harness.html?mode={a.mode}&tag={a.tag}&presets={a.presets}' + ('&tiles=1' if tiles else '')
    view.load_uri(url)

    def tick():
        if state['done'] is not None or time.time() - t0 > a.timeout:
            Gtk.main_quit()
            return False
        return True
    GLib.timeout_add(200, tick)
    Gtk.main()
    result = state['done'] if state['done'] is not None else {'error': f'timed out after {a.timeout} s'}
    with open(os.path.join(out, f'{a.tag}-memory.json'), 'w') as f:
        json.dump({'marks': state['marks'], 'result': result, 'seconds': round(time.time() - t0, 1),
                   'env': {k: os.environ.get(k) for k in ('GDK_BACKEND', 'WAYLAND_DISPLAY', 'DISPLAY', 'WLR_RENDER_DRM_DEVICE', 'LIBGL_ALWAYS_SOFTWARE')}}, f, indent=1)
    srv.shutdown()
    print(f'[{a.tag}] {"ERROR " + result["error"] if result.get("error") else "done"} in {time.time() - t0:.0f} s', flush=True)
    return 1 if result.get('error') else 0


if __name__ == '__main__':
    sys.exit(main())
