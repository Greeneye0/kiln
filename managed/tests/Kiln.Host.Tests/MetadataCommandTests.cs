// SPDX-License-Identifier: MIT
using System.Text.Json;
using Xunit;

namespace Kiln.Host.Tests;

public sealed class MetadataCommandTests
{
    [Theory]
    [InlineData("refresh-metadata")]
    [InlineData("refresh-metadata --all one")]
    [InlineData("refresh-metadata one two")]
    [InlineData("refresh-metadata -a")]
    [InlineData("refresh-metadata mod\nreload")]
    public void RejectsInvalidRequestsBeforeSchedulingReads(string text)
    {
        var command = new MetadataCommand();
        bool? ok = null;
        command.Start(text.Split(' '), _ => throw new InvalidOperationException(), (success, _, _) => ok = success);
        Assert.False(ok);
    }

    [Fact]
    public async Task RunsOffTheStepSerializesReadsAndPreservesPartialResults()
    {
        var command = new MetadataCommand();
        var entered = new TaskCompletionSource<string?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<MetadataRefreshResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var answer = new TaskCompletionSource<(bool Ok, object? Data)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var timeout = TimeSpan.FromSeconds(10);
        command.Start(["refresh-metadata", "--all"], target =>
        {
            entered.SetResult(target);
            return release.Task;
        }, (ok, _, data) => answer.SetResult((ok, data)));
        Assert.Null(await entered.Task.WaitAsync(timeout));
        Assert.False(answer.Task.IsCompleted);
        bool? second = null;
        command.Start(["refresh-metadata", "test"], _ => throw new InvalidOperationException(), (ok, _, _) => second = ok);
        Assert.False(second);

        var report = new MetadataRefreshResult();
        report.Changed.Add("updated");
        report.Unchanged.Add("same");
        report.Failed.Add(new("broken", "InvalidJson"));
        report.Missing.Add("removed");
        release.SetResult(report);
        var result = await answer.Task.WaitAsync(timeout);
        Assert.False(result.Ok);
        var data = JsonSerializer.SerializeToElement(result.Data);
        Assert.Equal("updated", data.GetProperty("changed")[0].GetString());
        Assert.Equal("same", data.GetProperty("unchanged")[0].GetString());
        Assert.Equal("broken", data.GetProperty("failed")[0].GetProperty("id").GetString());
        Assert.Equal("InvalidJson", data.GetProperty("failed")[0].GetProperty("reason").GetString());
        Assert.Equal("removed", data.GetProperty("missing")[0].GetString());
    }

    [Fact]
    public async Task SingleIdCanRunAfterAnUnavailableOrFailedRead()
    {
        var command = new MetadataCommand();
        string? target = null;
        async Task<bool> Run(Func<string?, Task<MetadataRefreshResult>>? reader)
        {
            var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            command.Start(["refresh-metadata", "my-mod"], reader, (ok, _, _) => result.SetResult(ok));
            return await result.Task.WaitAsync(TimeSpan.FromSeconds(10));
        }
        Assert.False(await Run(null));
        Assert.False(await Run(_ => throw new IOException("test failure")));
        Assert.False(await Run(_ => Task.FromResult(new MetadataRefreshResult { Missing = { "my-mod" } })));
        Assert.True(await Run(id =>
        {
            target = id;
            return Task.FromResult(new MetadataRefreshResult { Changed = { "my-mod" } });
        }));
        Assert.Equal("my-mod", target);
    }
}
