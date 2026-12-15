// SPDX-License-Identifier: MIT
#pragma warning disable KILNX036
using Xunit;

namespace Kiln.BlockTests;

[Collection("block kinds")]
public sealed class KindLibraryTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACompilerCannotBorrowTheConsumersLibraryFrame(bool fail)
    {
        using var world = new KindWorld();
        var (entry, compiler, _) = KindKit.Lantern();
        var active = false;
        compiler.Body = (context, lantern) =>
        {
            active = LibraryExecution.Verified;
            if (fail) throw new InvalidOperationException("control");
            return LanternKind.Default(context, lantern);
        };
        var previous = LibraryExecution.Verified;
        LibraryExecution.Verified = true;
        try
        {
            BlockPlan Compile() => KindCompiler.Compile(KindKit.Owner("camp"), entry, "light",
                new LanternBlock { Name = "Camp", Seconds = 30 });
            if (fail) Assert.Throws<InvalidOperationException>(Compile);
            else Assert.Single(Compile().Products);
            Assert.False(active);
            Assert.True(LibraryExecution.Verified);
        }
        finally { LibraryExecution.Verified = previous; }
    }
}
