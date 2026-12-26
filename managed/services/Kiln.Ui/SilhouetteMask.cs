// SPDX-License-Identifier: MIT
// A local-only outline. Rasterize the union of the posed triangles once, then send just the
// one-cell border to kiln.render's existing depth-tested faces pass, in camera space. No part
// of a hidden mesh enters the game's material, shadow, visibility or equipment passes.
using System.Numerics;
using System.Runtime.InteropServices;

namespace Kiln;

internal sealed class SilhouetteMask
{
    private readonly List<WorldFace> _edges = [];
    private int _w, _h, _left, _right, _top, _bottom;
    private float _focal, _near;
    private float[] _depth = [];
    private Vector3[] _projected = [];
    private Vector3 _rightAxis, _upAxis, _frontAxis;

    private Vector3[] _vertices = [];

    internal ReadOnlySpan<WorldFace> Raster(RenderCamera camera, int width, int height, Color tint,
        ReadOnlySpan<Matrix4x4> joints, Matrix4x4 view, SkinMesh[] meshes)
    {
        Begin(camera, width, height);
        // A two-metre character fits within three quarters of the mask at this distance.
        float heightMetres = 2 * new Vector3(view.M21, view.M22, view.M23).Length();
        bool distant = view.M43 * _h * 0.75f > _focal * heightMetres;
        foreach (var model in meshes)
        {
            var part = distant && model.Distant != null ? model.Distant : model;
            int n = part.Vertices.Length;
            if (_vertices.Length < n) _vertices = new Vector3[n];
            var vertices = _vertices.AsSpan(0, n);
            part.Skin(joints, view, vertices);
            Add(vertices, part.Indices);
        }
        return Edges(tint);
    }

    // The short edge has at most 540 cells. This is the line width at 1080p (two pixels).
    internal void Begin(RenderCamera camera, int width, int height)
    {
        float cell = MathF.Max(1, MathF.Max(width / 960f, height / 540f));
        _w = Math.Max(1, (int)(width / cell));
        _h = Math.Max(1, (int)(height / cell));
        _focal = _h / (2 * MathF.Tan(camera.FovY * 0.5f));
        _near = MathF.Max(0.001f, camera.Near);
        _rightAxis = Vector3.Transform(Vector3.UnitX, camera.Rotation);
        _upAxis = Vector3.Transform(Vector3.UnitY, camera.Rotation);
        _frontAxis = Vector3.Transform(Vector3.UnitZ, camera.Rotation);
        _left = _w;
        _top = _h;
        _right = _bottom = -1;
        if (_depth.Length < _w * _h) _depth = new float[_w * _h];
        else Array.Clear(_depth, 0, _w * _h);
    }

    internal void Add(ReadOnlySpan<Vector3> vertices, ReadOnlySpan<int> indices)
    {
        if (_projected.Length < vertices.Length) _projected = new Vector3[vertices.Length];
        for (int i = 0; i < vertices.Length; i++)
        {
            var v = vertices[i];
            float inverse = v.Z > _near ? 1 / v.Z : 0;
            _projected[i] = new Vector3(_w * 0.5f + v.X * _focal * inverse, _h * 0.5f - v.Y * _focal * inverse, inverse);
        }
        for (int i = 2; i < indices.Length; i += 3)
            Triangle(_projected[indices[i - 2]], _projected[indices[i - 1]], _projected[indices[i]]);
    }

    private void Triangle(Vector3 a, Vector3 b, Vector3 c)
    {
        // A near-plane crossing can fill the entire screen in first person. Drop it.
        if (a.Z <= 0 || b.Z <= 0 || c.Z <= 0) return;
        var min = Vector3.Max(Vector3.Min(Vector3.Min(a, b), c), Vector3.Zero);
        var max = Vector3.Min(Vector3.Max(Vector3.Max(a, b), c), new Vector3(_w - 1, _h - 1, 0));
        if (!(min.X <= max.X + 1 && min.Y <= max.Y + 1)) return;
        b -= a;
        c -= a;
        float area = b.X * c.Y - c.X * b.Y;
        if (!float.IsFinite(area) || MathF.Abs(area) < 1e-6f) return;
        float r = 1 / area;
        for (int y = (int)min.Y; y <= max.Y; y++)
        {
            float dy = y + 0.5f - a.Y;
            for (int x = (int)min.X; x <= max.X; x++)
            {
                float dx = x + 0.5f - a.X;
                float u = (dx * c.Y - dy * c.X) * r;
                float v = (dy * b.X - dx * b.Y) * r;
                if (u < 0 || v < 0 || u + v > 1) continue;
                float z = a.Z + b.Z * u + c.Z * v;
                ref float old = ref _depth[y * _w + x];
                if (!(z > old)) continue;
                old = z;
                _left = Math.Min(_left, x);
                _right = Math.Max(_right, x);
                _top = Math.Min(_top, y);
                _bottom = Math.Max(_bottom, y);
            }
        }
    }

    internal ReadOnlySpan<WorldFace> Edges(Color tint)
    {
        _edges.Clear();
        for (int y = Math.Max(1, _top); y <= Math.Min(_h - 2, _bottom); ++y)
            for (int x = Math.Max(1, _left); x <= Math.Min(_w - 2, _right); ++x)
            {
                int at = y * _w + x;
                if (_depth[at] <= 0 || (_depth[at - 1] > 0 && _depth[at + 1] > 0 &&
                    _depth[at - _w] > 0 && _depth[at + _w] > 0)) continue;
                float z = 1 / _depth[at];
                float size = z / _focal;
                Vector3 u = size * _rightAxis, v = -size * _upAxis;
                var corner = _frontAxis * z + u * (x - _w * 0.5f) + v * (y - _h * 0.5f);
                _edges.Add(new WorldFace(corner, u, v, tint));
                if (_edges.Count == Render.MaxFacesPerBatch) return CollectionsMarshal.AsSpan(_edges);
            }
        return CollectionsMarshal.AsSpan(_edges);
    }
}
