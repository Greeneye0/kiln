// SPDX-License-Identifier: MIT
using System.Runtime.InteropServices;
using Xunit;
using ContentTable = Kiln.ContentNative.Table;
using StateTable = Kiln.PlayerStates.Native.Table;

namespace Kiln.Contract.Tests;

public sealed unsafe class ServiceTailTests
{
    [Fact]
    public void Offer_texts_follow_own_text()
    {
        Assert.Equal(304, (int)Marshal.OffsetOf<ContentTable>(nameof(ContentTable.OwnText)));
        Assert.Equal(312, (int)Marshal.OffsetOf<ContentTable>(nameof(ContentTable.ReplaceOfferTexts)));
        Assert.Equal(320, (int)Marshal.OffsetOf<ContentTable>(nameof(ContentTable.GameItemText)));
        Assert.Equal(328, (int)Marshal.OffsetOf<ContentTable>(nameof(ContentTable.ExportGameTexts)));
        Assert.Equal(336, (int)Marshal.OffsetOf<ContentTable>(nameof(ContentTable.ReplaceGameTexts)));
        Assert.Equal(344, (int)Marshal.OffsetOf<ContentTable>(nameof(ContentTable.ItemDefinitionVersion)));
        Assert.Equal(352, (int)Marshal.OffsetOf<ContentTable>(nameof(ContentTable.ItemDefinitions)));
        Assert.Equal(360, sizeof(ContentTable));
    }

    [Fact]
    public void Player_input_follows_the_attribute_readers()
    {
        Assert.Equal(176, (int)Marshal.OffsetOf<StateTable>(nameof(StateTable.AttributesField)));
        Assert.Equal(184, (int)Marshal.OffsetOf<StateTable>(nameof(StateTable.AttributesBytes)));
        Assert.Equal(192, (int)Marshal.OffsetOf<StateTable>(nameof(StateTable.InputFields)));
        Assert.Equal(200, (int)Marshal.OffsetOf<StateTable>(nameof(StateTable.InputSession)));
        Assert.Equal(208, (int)Marshal.OffsetOf<StateTable>(nameof(StateTable.ReadInput)));
        Assert.Equal(216, sizeof(StateTable));
    }
}
