// SPDX-License-Identifier: MIT
using System.Diagnostics;
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

/// <summary>Kiln.LibraryCheck as the CLI runs it: its own process, one JSON request on stdin, one reply line.</summary>
public sealed class LibraryCheckTests : ModsFixture
{
    private (int Exit, JsonElement Reply) Check(string[] ids, string[] order)
    {
        var files = ids.Select(id => new
        {
            id,
            version = "1.0.0",
            path = WriteManifest(id, $$"""{"id":"{{id}}","version":"1.0.0","apiVersion":"0.2","entryAssembly":"M.dll"}"""),
            archiveSha256 = (string?)null,
        }).ToArray();
        var start = new ProcessStartInfo("dotnet")
        {
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
        };
        start.ArgumentList.Add(Path.Combine(SampleOutput("Kiln.LibraryCheck"), "Kiln.LibraryCheck.dll"));
        using var process = Process.Start(start)!;
        process.StandardInput.Write(JsonSerializer.Serialize(new { format = 1, mode = "server", order, files }));
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        process.WaitForExit();
        // the CLI reads no more than this of a reply
        Assert.InRange(output.Length, 1, 8192);
        return (process.ExitCode, JsonDocument.Parse(output).RootElement.Clone());
    }

    private string Refusal(string[] ids, string[] order)
    {
        var (exit, reply) = Check(ids, order);
        Assert.Equal(1, exit);
        Assert.False(reply.GetProperty("accepted").GetBoolean());
        return reply.GetProperty("reason").GetString()!;
    }

    [Fact]
    public void TheLoadersOwnOrderIsAccepted()
    {
        var (exit, reply) = Check(["banana", "apple"], ["apple", "banana"]);
        Assert.True(exit == 0, reply.ToString());
        Assert.True(reply.GetProperty("accepted").GetBoolean());
    }

    [Fact]
    public void TheSamePackagesInAnotherOrderShowBothOrders() =>
        Assert.Equal("The loader selected the same packages in a different order. " +
            "Loader order: apple, banana, cherry. Requested order: cherry, apple, banana.",
            Refusal(["apple", "banana", "cherry"], ["cherry", "apple", "banana"]));

    [Theory]
    [InlineData("apple")]
    [InlineData("banana,apple,cherry")]
    [InlineData("apple,apple")]
    [InlineData("apple,banana,banana")]
    [InlineData("banana,Apple")]
    [InlineData("C:/Users/someone/mods,apple")]
    public void OtherPackagesKeepTheirOwnRefusal(string order) =>
        Assert.Equal("The loader selected different packages. Check the target role and dependencies.",
            Refusal(["apple", "banana"], order.Split(',')));

    [Fact]
    public void ALongSelectionIsShownFromWhereTheOrdersPart()
    {
        var ids = Enumerable.Range(100, 200).Select(n => $"a-mod-with-a-rather-long-name-{n}").ToArray();
        string[] asked = [.. ids[..150], ids[151], ids[150], .. ids[152..]];
        var reason = Refusal(ids, asked);
        Assert.Contains($"Loader order: (after the same first 150) {ids[150]}, {ids[151]}, ", reason);
        Assert.Contains($"Requested order: (after the same first 150) {ids[151]}, {ids[150]}, ", reason);
        Assert.EndsWith(" more.", reason);
    }
}
