// SPDX-License-Identifier: MIT
using Xunit;

namespace Kiln;

/// <summary>Symbolic links for tests that need one. Windows makes them only with Developer Mode on or the right to create
/// symbolic links: without it (ERROR_PRIVILEGE_NOT_HELD) the test is skipped, with that reason, instead of failing. Any
/// other error still fails the test, and Linux and macOS always make the link. Also linked into Kiln.Blocks.Tests,
/// Kiln.Network.Tests, Kiln.Sdk.Tests and Kiln.Ui.Tests.</summary>
internal static class TestLinks
{
    private const int PrivilegeNotHeld = unchecked((int)0x80070522);  // HRESULT_FROM_WIN32(ERROR_PRIVILEGE_NOT_HELD, 1314)

    public static FileSystemInfo Directory(string path, string target) =>
        Make(() => System.IO.Directory.CreateSymbolicLink(path, target));

    public static FileSystemInfo File(string path, string target) =>
        Make(() => System.IO.File.CreateSymbolicLink(path, target));

    private static FileSystemInfo Make(Func<FileSystemInfo> make)
    {
        try { return make(); }
        catch (IOException e) when (OperatingSystem.IsWindows() && e.HResult == PrivilegeNotHeld)
        {
            Assert.Skip("this Windows account cannot create symbolic links (turn on Developer Mode or grant the right): " + e.Message);
            throw;  // not reached: Assert.Skip throws
        }
    }
}
