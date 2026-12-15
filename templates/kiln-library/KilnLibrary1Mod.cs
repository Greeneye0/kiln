namespace KilnLibrary1;

/// <summary>Community library provider: publishes kiln-mod-id:api.quote, api.adjust and api.quoted.</summary>
public sealed class KilnLibrary1Mod : global::Kiln.Mod
{
    private global::Kiln.LibraryModifierSource<string, long> _adjust;
    private global::Kiln.LibraryNoticeSource<long> _quoted;

    public override void OnLoad()
    {
        _adjust = Context.Libraries.Define(global::Kiln.Contracts.KILN_CONTRACT_OWNER.KILN_CONTRACT_AREA.Adjust);
        _quoted = Context.Libraries.Define(global::Kiln.Contracts.KILN_CONTRACT_OWNER.KILN_CONTRACT_AREA.Quoted);
        Context.Libraries.Provide(global::Kiln.Contracts.KILN_CONTRACT_OWNER.KILN_CONTRACT_AREA.Quote, Quote);
    }

    private global::Kiln.LibraryAnswer<long> Quote((string item, long amount) request)
    {
        if (string.IsNullOrWhiteSpace(request.item) || request.amount < 0)
            return global::Kiln.LibraryAnswer<long>.Reject();

        var world = Context.Libraries.World;
        var adjusted = _adjust.Apply(world, request.item, request.amount);
        if (!adjusted.Succeeded)
            return global::Kiln.LibraryAnswer<long>.Reject();

        if (_quoted.Publish(world, adjusted.Value) != global::Kiln.LibraryStatus.Success)
            return global::Kiln.LibraryAnswer<long>.Reject();

        return global::Kiln.LibraryAnswer<long>.Accept(adjusted.Value);
    }
}
