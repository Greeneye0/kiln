// SPDX-License-Identifier: MIT
// Block kinds a mod adds (docs/kiln/modding/block-kinds.md): a provider mod registers a typed record and a pure compiler
// that turns it into one built-in primary block (item, weapon, spell, status or effect) and up to 32 effects. Kiln freezes
// what the compiler returns and lowers it with its own compilers; provider code never touches a service.
namespace Kiln;

/// <summary>A block kind's compiler. <see cref="Compile"/> is pure: it reads the block and the context, and returns
/// <see cref="BlockCompileContext.Plan"/>. It runs once per compile, never again for a plan that was made, and must not
/// call <see cref="Blocks.Compile{T}"/>, <see cref="Blocks.RegisterKind{T}"/> or <see cref="Blocks.Apply"/>.
/// This interface never gets another member: later facilities are other interfaces a compiler may also implement.</summary>
public interface IBlockKind<T> where T : class, IBlock
{
    /// <summary>What <paramref name="block"/> becomes. <paramref name="context"/> is valid only until this returns.</summary>
    BlockPlan Compile(BlockCompileContext context, T block);
}

/// <summary>What a block kind is called and asks for. Kiln copies it at registration.</summary>
public sealed record BlockKindDescriptor
{
    /// <summary><c>provider-mod:kind</c>. The part before the colon is the registering mod's id.</summary>
    public required string Id { get; init; }
    /// <summary>The section of blocks/*.json this kind reads: <c>provider-mod:plural</c>.</summary>
    public required string JsonSection { get; init; }
    /// <summary>The format of the kind's blocks. Only 1.</summary>
    public int Format { get; init; } = 1;
    /// <summary>JSON Schema (2020-12) of one block's payload, without <c>format</c>. At most 64 KiB; only local <c>#</c> references. Kept for
    /// editors and tools: Kiln does not check a block against it (a block is read strictly into the record type instead).</summary>
    public required string SchemaJson { get; init; }
    /// <summary>Capability names a plan of this kind needs when it is applied.</summary>
    public IReadOnlyList<string> Requires { get; init; } = [];
    /// <summary>The least this kind asks of players' games. What a plan's products ask can only raise it.</summary>
    public ClientsLevel Clients { get; init; }
}

/// <summary>The built-in blocks a kind may make.</summary>
public enum BuiltInBlockProductKind
{
    /// <summary>An <see cref="ItemBlock"/>.</summary>
    Item,
    /// <summary>A <see cref="WeaponBlock"/>.</summary>
    Weapon,
    /// <summary>A <see cref="SpellBlock"/>.</summary>
    Spell,
    /// <summary>A <see cref="StatusBlock"/>.</summary>
    Status,
    /// <summary>An <see cref="EffectBlock"/>.</summary>
    Effect,
}

/// <summary>One frozen built-in block of a plan. Made by <see cref="BlockCompileContext"/>'s factories.</summary>
public sealed class BlockProduct
{
    internal BlockProduct(object context, string key, BuiltInBlockProductKind kind, string canonicalJson, int nodes)
    {
        Context = context;
        Key = key;
        Kind = kind;
        CanonicalJson = canonicalJson;
        Nodes = nodes;
    }

    internal object Context { get; }
    internal int Nodes { get; }
    /// <summary>The product's name inside its plan.</summary>
    public string Key { get; }
    /// <summary>Which built-in block it is.</summary>
    public BuiltInBlockProductKind Kind { get; }
    /// <summary>The built-in block, as canonical JSON (the shape blocks/*.json takes, keys in ordinal order).</summary>
    public string CanonicalJson { get; }
}

/// <summary>What one block of an external kind becomes: frozen. Made by <see cref="BlockCompileContext.Plan"/>; nothing of
/// it changes afterwards, whatever the provider or the author does with the objects they passed.</summary>
public sealed class BlockPlan
{
    internal BlockPlan(object context, KindEntry kind, KindOwner consumer, ulong requestId, string name, string primaryKey, string inputHash, BlockProduct[] products, string recordJson)
    {
        Context = context;
        Kind = kind;
        Consumer = consumer;
        RequestId = requestId;
        KindId = kind.Id;
        ConsumerModId = consumer.ModId;
        Name = name;
        PrimaryKey = primaryKey;
        InputHash = inputHash;
        _products = products;
        RecordJson = recordJson;
        Requires = kind.Descriptor.Requires;
        Clients = kind.Descriptor.Clients;
    }

    private readonly BlockProduct[] _products;
    internal object Context { get; }
    internal KindEntry Kind { get; }
    internal KindOwner Consumer { get; }
    internal ulong RequestId { get; }
    /// <summary>The author's record as canonical JSON: what the provider compiled.</summary>
    internal string RecordJson { get; }
    internal IReadOnlyList<string> Requires { get; }
    internal ClientsLevel Clients { get; }
    internal IReadOnlyList<KindCompiler.Identity> Dependencies { get; init; } = [];
    internal KindQuery? Query { get; init; }
    /// <summary>The public operation named by this frozen plan, or null for a plan without behavior.
    /// This identifier carries no permission to invoke it.</summary>
    [System.Diagnostics.CodeAnalysis.Experimental("KILNX036")]
    public string? QueryId => Query?.Id;
    /// <summary>A copy of the author's record, for the handle's <c>Block</c>. Informational: the plan does not read it.</summary>
    internal IBlock? Projection { get; set; }
    internal BlockProduct Primary => _products.First(p => p.Key == PrimaryKey);

    /// <summary>The kind that compiled it: <c>provider-mod:kind</c>.</summary>
    public string KindId { get; }
    /// <summary>The consumer mod: whose block this is.</summary>
    public string ConsumerModId { get; }
    /// <summary>The block's name in the consumer mod.</summary>
    public string Name { get; }
    /// <summary>The <see cref="BlockProduct.Key"/> of the product that is the plan's primary block. Every other product is an effect.</summary>
    public string PrimaryKey { get; }
    /// <summary>SHA-256 (hex) of the canonical record, descriptor, frozen products, selected primary and any query input.</summary>
    public string InputHash { get; }
    /// <summary>The products, in key order. A copy.</summary>
    public IReadOnlyList<BlockProduct> Products => Array.AsReadOnly((BlockProduct[])_products.Clone());
}

/// <summary>What <see cref="Blocks.RegisterKind{T}"/> gives the provider: dispose it to take the kind away. Plans already
/// applied stay; nothing compiles with the kind afterwards.</summary>
public sealed class BlockKindRegistration : IDisposable
{
    private readonly KindEntry _entry;
    internal BlockKindRegistration(KindEntry entry) => _entry = entry;

    /// <summary>The kind's id: <c>provider-mod:kind</c>.</summary>
    public string Id => _entry.Id;

    /// <summary>Takes the kind away. Only the mod instance that registered it may; again by it does nothing.</summary>
    [AnyThread]
    public void Dispose() => KindRegistry.Dispose(_entry, KindOwner.Caller());
}

/// <summary>What <see cref="Blocks.RegisterKind{T}"/> answers.</summary>
public sealed record BlockKindResult : IKilnResult
{
    /// <summary>True when the kind was registered.</summary>
    public bool Ok { get; init; }
    /// <summary>Why it was not (<c>AlreadyRegistered</c>, <c>TooManyKinds</c>). Empty when <see cref="Ok"/>.</summary>
    public string Reason { get; init; } = "";
    /// <summary>The registration: dispose it to take the kind away. Null when the kind was not registered.</summary>
    public BlockKindRegistration? Registration { get; init; }
}

/// <summary>A kind was registered, or (<see cref="Removed"/>) taken away. Posted on the tick thread.</summary>
public sealed class BlockKindRegisteredEvent : KilnEvent
{
    internal BlockKindRegisteredEvent(string kindId, string providerModId, bool removed)
    {
        KindId = kindId;
        ProviderModId = providerModId;
        Removed = removed;
    }

    /// <summary>The kind that was registered or taken away: <c>provider-mod:kind</c>.</summary>
    public string KindId { get; }
    /// <summary>The id of the mod that registered the kind.</summary>
    public string ProviderModId { get; }
    /// <summary>True when the kind was taken away, false when it was registered.</summary>
    public bool Removed { get; }
}

/// <summary>Where a block of an external kind stands for its consumer mod.</summary>
public enum BlockApplyState
{
    /// <summary>Compiled, and waiting: for the game's content to be ready, for a block of another mod it names, or (registered already)
    /// for its parts at content ready to be done: its rules, programs that name the game's values, checks and icons, and kiln.content's
    /// answer about its definitions (a few seconds after content is ready). Nothing of it is published while it waits:
    /// <see cref="Blocks.Find"/> does not give the block yet.</summary>
    PendingContent,
    /// <summary>Every block of the plan is registered and its parts at content ready are done; <see cref="Blocks.Find"/> gives the block.
    /// In a later content generation the plan is lowered again and replayed: it stays Applied, with a new <see cref="BlockApplyResult.Generation"/>
    /// once that is done, or becomes <see cref="Refused"/>.</summary>
    Applied,
    /// <summary>Not applied, and nothing of the plan is registered: a part at content ready that failed (<c>ContentReadyFailed</c>), also
    /// in a later content generation, or a frozen product that no longer lowers then (<c>RelowerFailed</c>), takes back what the plan had
    /// registered and unpublishes the block. Only when that cannot be done does <see cref="BlockApplyResult.Reason"/> end by saying what stays
    /// until the mod unloads. <see cref="BlockApplyResult.Reason"/> says why.</summary>
    Refused,
    /// <summary>It was there and went with its mod, or the plan was never submitted.</summary>
    Removed,
}

/// <summary>A snapshot of where a plan stands. <see cref="Ok"/> only when <see cref="State"/> is
/// <see cref="BlockApplyState.Applied"/>; otherwise <see cref="Reason"/> starts with one word for the cause
/// (<c>PendingContent</c>, <c>ProviderRetired</c>, <c>NameAlreadyApplied</c>, <c>NameTaken</c>, <c>StaleRequest</c>, <c>DependencyRefused</c>,
/// <c>RequiresOff</c>, <c>ClientsTooLow</c>, <c>Refused</c>, <c>ContentReadyFailed</c>, <c>RelowerFailed</c>, <c>Removed</c>). <c>ContentReadyFailed</c>: the plan was
/// registered, and a part at content ready failed (a program names a game value the game does not have, a rule the game refused, a
/// definition kiln.content could not take), at its first content ready or in a later content generation; the reason gives the first
/// problem, kiln.log every one. <c>RelowerFailed</c>: in a later content generation the plan's frozen products no longer lower.</summary>
public sealed record BlockApplyResult : IKilnResult
{
    /// <summary>True only when <see cref="State"/> is <see cref="BlockApplyState.Applied"/>.</summary>
    public bool Ok { get; init; }
    /// <summary>Why the plan is not applied: one word for the cause, then the detail (the causes are listed on <see cref="BlockApplyResult"/>). Empty when <see cref="Ok"/>.</summary>
    public string Reason { get; init; } = "";
    /// <summary>Where the plan stands.</summary>
    public BlockApplyState State { get; init; }
    /// <summary>The compile this answers for.</summary>
    public ulong RequestId { get; init; }
    /// <summary>Counts applications in this process: the same for a plan applied again, 0 before it is applied, a new one when the plan was
    /// replayed for a later content generation.</summary>
    public ulong Generation { get; init; }
    /// <summary>The game's content generation the plan was applied (or last replayed) against.</summary>
    public ulong ContentGeneration { get; init; }
    /// <summary>The GUID, id and game name of the plan's primary block: known as soon as the plan is submitted.</summary>
    public Guid Guid { get; init; }
    /// <summary>The game's id of the primary block (FNV-1a of <see cref="Guid"/>).</summary>
    public uint Id { get; init; }
    /// <summary>The game's debug name of the primary block.</summary>
    public string GameName { get; init; } = "";
}

/// <summary>A block of an external kind changed state for its mod: applied, refused, or gone. Posted on the tick thread,
/// once per change.</summary>
public sealed class BlockApplicationChangedEvent : KilnEvent
{
    internal BlockApplicationChangedEvent(string modId, string name, BlockApplyResult before, BlockApplyResult after)
    {
        ModId = modId;
        Name = name;
        Before = before;
        After = after;
    }

    /// <summary>The id of the consumer mod: whose block it is.</summary>
    public string ModId { get; }
    /// <summary>The block's name in that mod.</summary>
    public string Name { get; }
    /// <summary>Where the plan stood before the change.</summary>
    public BlockApplyResult Before { get; }
    /// <summary>Where the plan stands now.</summary>
    public BlockApplyResult After { get; }
}
