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

    [MethodImpl(MethodImplOptions.NoInlining)] // resolve host dependencies before this method's ModManager is JIT-compiled
    internal static void Prepare(IHostServices host, string mods, string data, HostProfile profile, bool pin = false,
        ModManagerOptions? options = null)
    {
        using var manager = new ModManager(host, mods, profile.DataDirectory ?? data, options ?? new ModManagerOptions { Profile = profile });
        manager.PreparePackageFiles(deferUnknownCapabilities: true);
        if (pin) _prepared = manager.TakePackages();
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
                    Capability = host.Capability,
                });
        }
        finally { context.Resolving -= Resolve; }
    }

    private sealed class PreflightHost(nint pointer) : IHostServices
    {
        private readonly nint _caps = LookupCaps((KilnApi*)pointer);

        internal bool HasFeature(string name) =>
            ((KilnApi*)pointer)->Feature != null && NativeCalls.WithUtf8(name, s => ((KilnApi*)pointer)->Feature(s) != 0);

        internal Func<string, Capability>? Capability => _caps != 0 ? LookupCapability : null;

        public ulong OwnerCreate(string id) => throw new InvalidOperationException("package preflight cannot create mod owners");
        public void OwnerRevoke(ulong owner) => throw new InvalidOperationException("package preflight cannot revoke mod owners");
        public void Log(LogLevel level, string text) => NativeCalls.WithUtf8(text, s =>
        {
            ((KilnApi*)pointer)->Log(0, (int)level, s);
            return 0;
        });

        private static nint LookupCaps(KilnApi* api)
        {
            if (api == null || api->Service == null) return 0;
            var table = (Capabilities.CapsTable*)NativeCalls.WithUtf8(
                Capabilities.ServiceName, s => (nint)api->Service(s, Capabilities.ServiceVersion));
            if (table == null || table->Header.Size < (uint)sizeof(Capabilities.CapsTable) || table->Find == null)
                return 0;
            return (nint)table;
        }

        // Read-only lookup into kiln.caps v1 before boot_svc::decide and load_plugins run.
        // Never allocates an owner, subscribes, or binds Kiln.Capabilities.
        private Capability LookupCapability(string name)
        {
            var table = (Capabilities.CapsTable*)_caps;
            var bytes = Encoding.UTF8.GetBytes(name);
            Capabilities.CapRow row = default;
            row.Size = (uint)sizeof(Capabilities.CapRow);
            int rc;
            fixed (byte* p = bytes)
                rc = table->Find(new NativeStr { Ptr = p, Len = (nuint)bytes.Length }, &row);
            if (rc != KilnAbi.Ok)
                return new Capability(name, CapabilityState.Unavailable, CapabilityReason.Unknown,
                    "no capability of this name is registered", "");
            var state = row.State <= 2 ? (CapabilityState)row.State : CapabilityState.Unavailable;
            return new Capability(row.Name.ToString(), state, (CapabilityReason)row.Reason,
                row.Text.ToString(), row.Source.ToString())
            {
                SessionDependent = (row.Flags & 1u) != 0,
            };
        }
    }
}
