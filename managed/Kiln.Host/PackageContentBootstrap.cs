// SPDX-License-Identifier: MIT
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text;

namespace Kiln.Host;

/// <summary>File-only preflight before native plugins' on_ready. It never binds a mod, allocates a mod owner or calls mod code.</summary>
internal static unsafe class PackageContentBootstrap
{
    private static ModManager.PreparedPackages? _prepared;
    internal static ModManager.PreparedPackages? TakePrepared() => Interlocked.Exchange(ref _prepared, null);

    internal static void PinPrepared(ModManager.PreparedPackages prepared)
    {
        if (Interlocked.Exchange(ref _prepared, prepared) is { } previous)
        {
            foreach (var files in previous.Files.Values) files.RetirePackage();
            previous.Files.Clear();
            foreach (var lease in previous.Leases.Values) lease.Dispose();
            previous.Leases.Clear();
        }
    }

    [MethodImpl(MethodImplOptions.NoInlining)] // resolve host dependencies before this method's ModManager is JIT-compiled
    internal static void Prepare(IHostServices host, string mods, string data, HostProfile profile, bool pin = false,
        ModManagerOptions? options = null)
    {
        using var manager = new ModManager(host, mods, profile.DataDirectory ?? data, options ?? new ModManagerOptions { Profile = profile });
        using var timed = StartTimes.Measure(host.Log, "reading, checking and unpacking the mod packages");
        manager.PreparePackageFiles();
        if (pin) PinPrepared(manager.TakePackages());
    }

    internal static void Prepare(KilnApi* api)
    {
        // Host.Init installs the regular shared-assembly resolver later. Preflight needs its host siblings now too,
        // including Kiln.Testing, without loading any mod assembly or starting the full host.
        var context = AssemblyLoadContext.GetLoadContext(typeof(PackageContentBootstrap).Assembly) ?? AssemblyLoadContext.Default;
        var directory = Path.GetDirectoryName(typeof(PackageContentBootstrap).Assembly.Location)!;
        Assembly? Resolve(AssemblyLoadContext load, AssemblyName name)
        {
            var path = Path.Combine(directory, name.Name + ".dll");
            return File.Exists(path) ? load.LoadFromAssemblyPath(path) : null;
        }
        context.Resolving += Resolve;
        try
        {
            var host = new PreflightHost((nint)api);
            var profile = HostProfile.Read(api);
            var config = HostConfig.Read(Path.Combine(NativeCalls.Path(api, KilnAbi.PathKiln), "kiln.json"), host.Log);
            Prepare(host, NativeCalls.Path(api, KilnAbi.PathMods), NativeCalls.Path(api, KilnAbi.PathData), profile,
                pin: true, new ModManagerOptions
                {
                    Profile = profile,
                    Side = KilnAbi.SideName(api) == "client" ? ManifestSide.Client : ManifestSide.Server,
                    HostedServerMods = config.Hosted,
                    Libraries = LibraryInstallation.SelectForPreflight(config, api),
                    KilnVersion = api->Version().ToString(),
                    HasFeature = host.HasFeature,
                });
        }
        finally { context.Resolving -= Resolve; }
    }

    internal sealed class PreflightHost : IHostServices
    {
        private const uint CapFlagSession = 1; // KILN_CAP_FLAG_SESSION (kiln_caps.h)
        private readonly nint _pointer;
        private readonly Capabilities.CapsTable* _caps;

        internal PreflightHost(nint pointer)
        {
            _pointer = pointer;
            var api = (KilnApi*)pointer;
            if (api != null && api->Service != null)
            {
                var table = (Capabilities.CapsTable*)NativeCalls.WithUtf8(
                    Capabilities.ServiceName, s => (nint)api->Service(s, Capabilities.ServiceVersion));
                if (table != null &&
                    table->Header.Size >= (uint)sizeof(Capabilities.CapsTable) &&
                    table->Header.Version >= Capabilities.ServiceVersion &&
                    table->Find != null)
                    _caps = table;
            }
        }

        // Preflight runs after caps::core_rows() but before boot_svc::decide() and load_plugins().
        // Reject only capabilities already registered in kiln.caps as fixed-unavailable or session-dependent;
        // defer unregistered service/boot rows (and missing/erroring kiln.caps) to HostRuntime.Start.
        internal bool HasFeature(string? name)
        {
            if (string.IsNullOrEmpty(name)) return false;
            if (_caps == null) return true;
            Capabilities.CapRow row = default;
            row.Size = (uint)sizeof(Capabilities.CapRow);
            var bytes = Encoding.UTF8.GetBytes(name);
            int rc;
            fixed (byte* p = bytes)
                rc = _caps->Find(new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, &row);
            if (rc != KilnAbi.Ok) return true;
            if ((row.Flags & CapFlagSession) != 0) return false;
            if (row.State == (uint)CapabilityState.Available) return true;
            // tasks.pool starts Unavailable/Faulted when worker threads have not started yet (retried every second);
            // defer so HostRuntime.Start re-evaluates it against the live capability registry.
            if (name == "tasks.pool" &&
                row.State == (uint)CapabilityState.Unavailable &&
                row.Reason == (uint)CapabilityReason.Faulted)
                return true;
            return false;
        }

        public ulong OwnerCreate(string id) => throw new InvalidOperationException("package preflight cannot create mod owners");
        public void OwnerRevoke(ulong owner) => throw new InvalidOperationException("package preflight cannot revoke mod owners");
        public void Log(LogLevel level, string text)
        {
            var api = (KilnApi*)_pointer;
            if (api == null || api->Log == null) return;
            NativeCalls.WithUtf8(text, s =>
            {
                api->Log(0, (int)level, s);
                return 0;
            });
        }
    }
}
