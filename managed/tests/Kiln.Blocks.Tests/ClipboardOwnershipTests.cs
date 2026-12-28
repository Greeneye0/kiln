// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Xunit;

namespace Kiln.BlockTests;

// No system clipboard is touched, including on win1. The fake models Win32's NULL-owner rule:
// after OpenClipboard(NULL), EmptyClipboard makes the owner NULL and SetClipboardData fails.
public sealed class ClipboardOwnershipTests
{
    private sealed class Clipboard : ClipboardText.Platform, IDisposable
    {
        internal readonly List<string> Calls = [];
        internal string Fail = "";
        internal bool NonNullOwner;
        internal nint Memory, Transferred;
        internal override nint Owner() => Fail == "owner" ? 0 : 42;
        internal override bool Open(nint owner) { Calls.Add("open"); NonNullOwner = owner != 0; return Fail != "open"; }
        internal override bool Close() { Calls.Add("close"); return true; }
        internal override bool Empty() { Calls.Add("empty"); return Fail != "empty"; }
        internal override nint Allocate(nuint bytes)
        {
            Calls.Add("allocate");
            return Fail == "allocate" ? 0 : Memory = Marshal.AllocHGlobal((int)bytes);
        }
        internal override nint Lock(nint h) { Calls.Add("lock"); return Fail == "lock" ? 0 : h; }
        internal override bool Unlock(nint h) { Calls.Add("unlock"); return true; }
        internal override nint Free(nint h) { Calls.Add("free"); Marshal.FreeHGlobal(h); Memory = 0; return 0; }
        internal override nint Put(nint h)
        {
            Calls.Add("put");
            if (Fail == "put-exception") throw new EntryPointNotFoundException();
            return NonNullOwner && Fail != "put" ? Transferred = h : 0;
        }
        internal string? Held;            // what another program put there
        internal nuint? HeldBytes;        // its block's size, when it is not the text's own with its zero
        internal override nint Take()
        {
            Calls.Add("take");
            if (Fail == "take-exception") throw new EntryPointNotFoundException();
            return Held is null ? 0 : Memory = Marshal.StringToHGlobalUni(Held);
        }
        internal override nuint Size(nint h) => HeldBytes ?? (nuint)(Held!.Length + 1) * 2;
        public void Dispose() { if (Memory != 0) Marshal.FreeHGlobal(Memory); }
    }

    [Fact]
    public void A_copy_has_a_real_owner_and_transfers_terminated_utf16()
    {
        using var api = new Clipboard();
        Assert.True(ClipboardText.SetWithPlatform("é\U0001f525", api));
        Assert.True(api.NonNullOwner);
        Assert.NotEqual(0, api.Transferred);
        Assert.Equal("é\U0001f525", Marshal.PtrToStringUni(api.Transferred));
        Assert.DoesNotContain("free", api.Calls);
        Assert.Equal("close", api.Calls[^1]);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("open")]
    [InlineData("allocate")]
    [InlineData("lock")]
    [InlineData("empty")]
    [InlineData("put")]
    [InlineData("put-exception")]
    public void Failure_closes_only_an_open_clipboard_and_frees_untransferred_memory(string fail)
    {
        using var api = new Clipboard { Fail = fail };
        Assert.False(ClipboardText.SetWithPlatform("text", api));
        Assert.Equal(0, api.Transferred);
        Assert.Equal(0, api.Memory);
        Assert.Equal(fail is "owner" or "open" or "allocate" or "lock" ? 0 : 1, api.Calls.Count(c => c == "close"));
        if (fail == "owner") Assert.Empty(api.Calls);
        if (fail == "empty") Assert.DoesNotContain("put", api.Calls);
        if (fail is "allocate" or "lock") Assert.DoesNotContain("empty", api.Calls);
    }

    [Theory]
    [InlineData("KILNUI1:abc", 100, "KILNUI1:abc")]
    [InlineData("KILNUI1:abc", 8, "KILNUI1:")]
    [InlineData("", 100, "")]
    [InlineData("one\0two", 100, "one")]
    public void A_paste_reads_no_more_than_it_was_asked_for_and_leaves_the_clipboard_as_it_is(string held, int max, string read)
    {
        using var api = new Clipboard { Held = held };
        Assert.Equal(read, ClipboardText.GetWithPlatform(max, api));
        Assert.Equal(["open", "take", "lock", "unlock", "close"], api.Calls);
    }

    [Fact]
    public void A_text_without_an_end_is_read_no_further_than_its_block()
    {
        using var api = new Clipboard { Held = "abcdef", HeldBytes = 7 };  // three letters and a half
        Assert.Equal("abc", ClipboardText.GetWithPlatform(100, api));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("open")]
    [InlineData("nothing")]
    [InlineData("lock")]
    [InlineData("take-exception")]
    public void A_paste_that_fails_is_no_text_and_closes_only_an_open_clipboard(string fail)
    {
        using var api = new Clipboard { Fail = fail, Held = fail == "nothing" ? null : "text" };
        Assert.Null(ClipboardText.GetWithPlatform(100, api));
        Assert.Equal(fail is "owner" or "open" ? 0 : 1, api.Calls.Count(c => c == "close"));
        Assert.DoesNotContain("free", api.Calls);
        Assert.DoesNotContain("empty", api.Calls);
    }
}
