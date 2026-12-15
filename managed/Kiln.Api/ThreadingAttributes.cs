// SPDX-License-Identifier: MIT
namespace Kiln;

/// <summary>Call this on the tick thread only. The KILN101 analyzer warns about other threads.</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class TickThreadOnlyAttribute : Attribute;

/// <summary>Marks a low-level API whose behavior may change with game builds. Informational only.</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class AdvancedApiAttribute : Attribute;

/// <summary>Works on the server only (a dedicated server, or the host of a local game).</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class ServerOnlyAttribute : Attribute;

/// <summary>Works on a game client only.</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class ClientOnlyAttribute : Attribute;

/// <summary>Safe to call from any thread.</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class AnyThreadAttribute : Attribute;

/// <summary>Call this only inside <see cref="Mod.OnBoot"/>, on the boot thread, before the game's entry point (a boot-author frame); no
/// tick, world or player exists there.</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class BootThreadOnlyAttribute : Attribute;

/// <summary>Use only on the owning registry callback's thread. GameStart is the data-stage thread; later points use
/// the active world's thread, except a WorldLoad pass re-authored on request (Registries.Reauthor, 0.2.0-dev.32), which runs
/// on a worker thread of Kiln's. Retained contexts fail with RegistryContextException after the callback or unload.</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class RegistryThreadOnlyAttribute : Attribute;

/// <summary>Call this on the game's render thread only (client).</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class RenderThreadAttribute : Attribute;

/// <summary>Runs on, or may be called from, a worker thread; never touch game state there.</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class WorkerThreadAttribute : Attribute;

/// <summary>Runs on, or must be called from, the game client's main thread: the thread that runs the game's own UI frame
/// and steps the client world. Not the render thread of Kiln's overlay (<see cref="RenderThreadAttribute"/>), not the
/// server tick. Code there reads what was cached on a tick; it never waits, blocks or calls server-world APIs.</summary>
[AttributeUsage(AttributeTargets.All)]
public sealed class ClientMainThreadAttribute : Attribute;
