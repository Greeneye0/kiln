// SPDX-License-Identifier: MIT
// What containers can be upgraded to in the game's storage window (since 1.0): the offers by template, handed to kiln-items on both
// sides (container_upgrade.cpp: the window's buttons, the server's check, the payment), and what follows an upgrade on the server.
// A joined player's game gets the server's offers (BaseStockNet): the player need not have the mod.
//
// Crafting stock: kiln-items has the payment and has set this one container; the setting is kept with it here, as
// Containers.SetCraftingStock would, for the mod whose block it is. The container stays the entity it was.
//
// Another container: the game puts the target there and hands it the old one's pages, so it is a new entity. What was set on
// the old one (its filter, crafting stock, area deposit) is found again by place and by the item it stands for, and moved over.
namespace Kiln;

/// <summary>One upgrade as kiln-items takes it.</summary>
/// <param name="Recipe">What is paid.</param>
/// <param name="Template">The template it becomes; its own for the crafting stock upgrade.</param>
/// <param name="Item">The item the new container stands for (UsedItem); 0 for crafting stock.</param>
/// <param name="As">What the block says.</param>
internal sealed record UpgradeOffer(Guid Recipe, Guid Template, uint Item, ContainerUpgrade As)
{
    public uint RecipeId => BlockIds.Fnv(Recipe);
}

internal enum UpgradeWhat : uint { Bigger, Stock, Refused }

internal enum UpgradeWhy : uint { None, NotOffered, NoBase, AlreadyStock, StockOff, OwnPage, Busy }

/// <summary>What became of one press of an upgrade button.</summary>
internal readonly record struct UpgradeRow(EntityId Container, EntityId Player, UpgradeWhat What, UpgradeWhy Why, WorldPosition At, Guid Target, uint Incarnation = 0);

/// <summary>The storage upgrade in kiln-items.</summary>
internal interface IContainerUpgrades
{
    int SetOffers(Guid template, UpgradeOffer? bigger, UpgradeOffer? stock);
    int DropOffers(Guid template);
    UpgradeRow[] TakeUpgrades();
    /// <summary>Null: upgrades work; else why not.</summary>
    string? UpgradesOff();
}

internal static class ContainerUpgrades
{
    private sealed record Kind(string Mod, string Block, UpgradeOffer? Bigger, UpgradeOffer? Stock);

    private sealed record Moving(EntityId Old, EntityId Player, uint Item, Guid Template, WorldPosition At, uint Incarnation)
    {
        public int Age;
        public List<ContainerRules.Rule>? Rules;
        public IReadOnlyDictionary<string, string>? Texts;
    }

    private const int GiveUp = 300;  // ticks: the game puts the new container there within a step or two

    private static readonly object Gate = new();
    private static readonly Dictionary<Guid, Kind> Kinds = [];
    private static readonly List<Moving> Waiting = [];
    private static readonly List<UpgradeRow> Deferred = [];
    private static readonly List<ContainerUpgradedEvent> Paid = [];
    private static readonly HashSet<Guid> Remote = [];  // a joined game: the kinds that are as its server says
    private static bool _leaveWatched;
    internal static IContainerUpgrades Native = new ContainersNative();

    /// <summary>A container's upgrades by the template it is placed as; both null: it has none, also when its template says so. For
    /// ContainerBlock and for a piece of the game's furniture that got storage. Null when it is set, else why it is not.</summary>
    internal static string? SetKind(string mod, Guid template, string block, UpgradeOffer? bigger, UpgradeOffer? stock)
    {
        lock (Gate)
        {
            if (Native.UpgradesOff() is { } off) return off;
            var rc = Remote.Contains(template) ? ContainersNative.Ok : Native.SetOffers(template, bigger, stock);
            if (rc != ContainersNative.Ok) return Native.UpgradesOff() ?? $"kiln-items answered {rc}";
            Kinds[template] = new Kind(mod, block, bigger, stock);
        }
        ContainerRules.EnsureTick();
        return null;
    }

    internal static void Forget(string mod)
    {
        lock (Gate)
            foreach (var t in Kinds.Where(x => x.Value.Mod == mod).Select(x => x.Key).ToList())
            {
                Kinds.Remove(t);
                if (!Remote.Contains(t)) Native.DropOffers(t);
            }
    }

    /// <summary>The server's kinds with an upgrade, for the games of its players.</summary>
    internal static UpgradeOfferList Offered()
    {
        lock (Gate)
            return Kinds.Values.All(k => k.Bigger is null && k.Stock is null) ? UpgradeOfferList.None
                : new([.. Kinds.Where(k => (k.Value.Bigger ?? k.Value.Stock) is not null).OrderBy(k => k.Key).Take(UpgradeOfferList.Max)
                    .Select(k => new UpgradeOfferRow(k.Key, k.Value.Bigger?.Recipe ?? default, k.Value.Bigger?.Template ?? default, k.Value.Stock?.Recipe ?? default))]);
    }

    /// <summary>A joined game: its server's offers, in place of what this game's own mods say for these kinds. None: its own again.</summary>
    internal static void SetRemote(UpgradeOfferList list)
    {
        lock (Gate)
        {
            foreach (var t in Remote.Where(t => list.Rows.All(r => r.Template != t)).ToList())
            {
                Remote.Remove(t);
                if (Kinds.TryGetValue(t, out var own)) Native.SetOffers(t, own.Bigger, own.Stock);
                else Native.DropOffers(t);
            }
            foreach (var r in list.Rows)
            {
                Remote.Add(r.Template);
                Native.SetOffers(r.Template, r.Bigger == default ? null : new(r.Bigger, r.Target, 0, new()), r.Stock == default ? null : new(r.Stock, r.Template, 0, new()));
            }
            if (list.Empty || _leaveWatched) return;
            _leaveWatched = true;
        }
        WatchLeave();
    }

    private static void WatchLeave()
    {
        var outer = ModContext.CurrentMod;
        ModContext.CurrentMod = null;  // Kiln's own subscription
        try
        {
            if (Network.Available) Network.Disconnected += static peer => { if (peer.IsServer) SetRemote(UpgradeOfferList.None); };
        }
        catch (Exception e) when (e is KilnUnavailableException or InvalidOperationException or TypeInitializationException)
        {
            BlocksBridge.Log(LogLevel.Warn, $"containers: the last server's storage upgrades stay until the next one's come ({e.Message})");
        }
        finally
        {
            ModContext.CurrentMod = outer;
        }
    }

    private static Kind? Of(Guid? template)
    {
        lock (Gate) return template is { } t ? Kinds.GetValueOrDefault(t) : null;
    }

    /// <summary>Whether containers of this template have upgrades of their own on this server.</summary>
    internal static bool HasOffers(Guid template) => Of(template) is { } k && (k.Bigger ?? k.Stock) is not null;

    /// <summary>What a placed container's window offers now.</summary>
    internal static (ContainerUpgrade? Bigger, ContainerUpgrade? Stock) Offers(EntityId entity)
    {
        if (Of(ContainerRules.World.Template(entity)) is not { } kind) return default;
        var stock = kind.Stock is not null && ContainerRules.Stock.Off(true) is null && ContainerRules.OwnStock(entity) is not true ? kind.Stock.As : null;
        return (kind.Bigger?.As, stock);
    }

    // The game's save can be taken immediately after payment, before the next service tick. Refresh the entity record
    // now, but never call a mod or send player notifications while the save is being serialized.
    internal static void Stage()
    {
        lock (Gate)
            if (Kinds.Count == 0) return;
        if (!ContainerRules.World.Running) return;
        foreach (var row in Native.TakeUpgrades())
            if (row.What == UpgradeWhat.Stock) Stocked(row);
            else Deferred.Add(row);
    }

    // The server's tick, before ContainerRules lets go of what no longer stands.
    internal static void Step()
    {
        lock (Gate)
            if (Kinds.Count == 0 && Waiting.Count == 0 && Paid.Count == 0 && Deferred.Count == 0) return;
        var rows = Native.TakeUpgrades();
        if (Deferred.Count != 0)
        {
            rows = [.. Deferred, .. rows];
            Deferred.Clear();
        }
        foreach (var row in rows)
            switch (row.What)
            {
                case UpgradeWhat.Stock:
                    Stocked(row);
                    break;
                case UpgradeWhat.Bigger:
                    Waiting.Add(new(row.Container, row.Player, ItemFor(row.Target), row.Target, row.At, row.Incarnation) { Texts = PlacedTextRules.TextsOf(row.Container) });
                    break;
                default:
                    if (!row.Player.IsNone) ContainerRules.World.Tell(row.Player, language => UpgradeTexts.Of(row.Why).For(language is { Length: > 0 } ? language : "en"));
                    var reason = (ContainerUpgradeRefusal)row.Why;
                    ContainerRules.World.Post(new ContainerUpgradeRefusedEvent(row.Container, row.Player,
                        Enum.IsDefined(reason) ? reason : ContainerUpgradeRefusal.Unknown));
                    break;
            }
        if (Paid.Count > 0)
        {
            var events = Paid.ToArray();
            Paid.Clear();
            foreach (var e in events) ContainerRules.World.Post(e);
        }
        if (Waiting.Count > 0)
            foreach (var m in Waiting.ToList()) Move(m);
    }

    private static uint ItemFor(Guid template)
    {
        lock (Gate) return Kinds.Values.FirstOrDefault(k => k.Bigger?.Template == template)?.Bigger?.Item ?? 0;
    }

    private static void Stocked(UpgradeRow row)
    {
        var world = ContainerRules.World;
        var life = world.Incarnation(row.Container);
        if ((row.Incarnation != 0 && life != 0 && row.Incarnation != life) || world.Template(row.Container) != row.Target ||
            world.Position(row.Container) is not { } at || at.DistanceTo(row.At) > 0.01)
        {
            ContainerRules.Stock.Set(row.Container.Value, null, null);
            world.Log(LogLevel.Warn, $"containers: paid upgrade for {row.Container} could no longer be matched to that container");
            return;
        }
        var mod = Of(row.Target)?.Mod ?? "";
        var set = ContainerRules.SetStock(row.Container, true, mod, keep: true);
        if (!set.Kept)
            ContainerRules.World.Log(LogLevel.Error, $"containers: container {row.Container} was upgraded to crafting stock and paid for, and it is not kept: {set.Message}");
        Paid.Add(new ContainerUpgradedEvent(row.Container, row.Container, row.Player, true));
    }

    private static void Move(Moving m)
    {
        var world = ContainerRules.World;
        m.Age++;
        if (m.Rules is null)
        {
            // The game can still take back the payment after the paid hook. Until the old one actually goes, leave
            // its settings and the replacement's first fill alone.
            var life = world.Incarnation(m.Old);
            if (world.Exists(m.Old) && (m.Incarnation == 0 || life == 0 || m.Incarnation == life))
            {
                if (m.Age >= 5) Waiting.Remove(m);
                return;
            }
            m.Rules = ContainerRules.Detach(m.Old, m.Incarnation);
            world.WillStand(m.Template, m.At);
        }
        if (m.Age > 5 && m.Age % 10 != 0) return;
        var now = world.At(m.Item, m.At);
        if (!now.IsNone && world.Template(now) == m.Template)
        {
            Waiting.Remove(m);
            if (m.Rules.Count > 0 && !ContainerRules.TakeOver(now, m.Rules))
                world.Log(LogLevel.Warn, $"containers: container {now} took the place of {m.Old}; its settings count until the world closes: the world keeps no data for it");
            PlacedTextRules.TakeOver(now, m.Texts);
            world.Post(new ContainerUpgradedEvent(now, m.Old, m.Player, false));
        }
        else if (m.Age >= GiveUp)
        {
            Waiting.Remove(m);
            world.Log(LogLevel.Warn, $"containers: container {m.Old} was upgraded, and what took its place was not found: what was set on it alone is gone, its items are not touched");
        }
    }

    internal static void Close()
    {
        Waiting.Clear();
        Deferred.Clear();
        Paid.Clear();
    }

    internal static void ResetForTests(IContainerUpgrades? native)
    {
        lock (Gate)
        {
            Kinds.Clear();
            Remote.Clear();
        }
        Close();
        Native = native ?? new ContainersNative();
    }
}

/// <summary>Why Kiln refused an upgrade of a placed container. No materials were charged. Since 1.0.</summary>
public enum ContainerUpgradeRefusal
{
    /// <summary>No more specific reason is available.</summary>
    Unknown = 0,
    /// <summary>The container does not offer the requested recipe and target together.</summary>
    NotOffered = 1,
    /// <summary>A stock upgrade needs a base around the container.</summary>
    NoBase = 2,
    /// <summary>The container already counts as crafting stock.</summary>
    AlreadyStock = 3,
    /// <summary>The server could not verify the container or apply the setting.</summary>
    Unavailable = 4,
    /// <summary>The inventory pages could not be transferred safely.</summary>
    UnsafePages = 5,
    /// <summary>Another upgrade of this container was accepted in this server step. Try again next step.</summary>
    Busy = 6,
}

/// <summary>Kiln refused an upgrade in the storage window. Posted on the server after the refusal.
/// The game's own checks for permission and ingredients do not raise this event. Since 1.0.</summary>
[ServerOnly]
public sealed class ContainerUpgradeRefusedEvent : KilnEvent, IEntityEvent
{
    internal ContainerUpgradeRefusedEvent(EntityId container, EntityId player, ContainerUpgradeRefusal reason) =>
        (Container, Player, Reason) = (container, player, reason);

    /// <summary>The container at the time of the request. Another upgrade may already have replaced it.</summary>
    public EntityId Container { get; }
    /// <summary>The player who tried the upgrade, or <see cref="EntityId.None"/> if unknown.</summary>
    public EntityId Player { get; }
    /// <summary>Why the upgrade did not go through.</summary>
    public ContainerUpgradeRefusal Reason { get; }
    /// <summary>Whether this is the player or the container involved in the refusal.</summary>
    /// <param name="entity">The entity to check.</param>
    public bool Involves(EntityId entity) => entity == Container || entity == Player;
    /// <summary>The refused request in one line for a log.</summary>
    public override string ToString() => $"player {Player} could not upgrade container {Container} ({Reason})";
}

/// <summary>A player upgraded a container from its storage window (<see cref="ContainerBlock.Upgrade"/>,
/// <see cref="ContainerBlock.StockUpgrade"/>). Posted on the server once it is done and paid. To refuse one before anything is paid,
/// cancel <c>ContainerActionEvent</c> with the action <c>Upgrade</c>.</summary>
[ServerOnly]
public sealed class ContainerUpgradedEvent : KilnEvent, IEntityEvent
{
    internal ContainerUpgradedEvent(EntityId container, EntityId before, EntityId player, bool craftingStock)
    {
        Container = container;
        Before = before;
        Player = player;
        CraftingStock = craftingStock;
    }

    /// <summary>The container that stands there now, with the items of the one before.</summary>
    public EntityId Container { get; }
    /// <summary>The container that was upgraded. Another one's place is taken by a new entity, and this one is gone; crafting stock
    /// keeps the container, and the two are the same.</summary>
    public EntityId Before { get; }
    /// <summary>The player who upgraded it; <see cref="EntityId.None"/> when the game names none.</summary>
    public EntityId Player { get; }
    /// <summary>True: it became crafting stock. False: another container took its place.</summary>
    public bool CraftingStock { get; }
    /// <summary>True when <paramref name="entity"/> is the container, the one before it or the player.</summary>
    /// <param name="entity">The entity.</param>
    public bool Involves(EntityId entity) => entity == Container || entity == Before || entity == Player;
    /// <summary>The event in one line, for a log.</summary>
    public override string ToString() => CraftingStock ? $"{Player} made container {Container} crafting stock" : $"{Player} upgraded container {Before}, which is {Container} now";
}

/// <summary>Why an upgrade was not made, in the languages the game ships.</summary>
internal static class UpgradeTexts
{
    internal static UiText Of(UpgradeWhy why) => why switch
    {
        UpgradeWhy.NoBase => NoBase,
        UpgradeWhy.AlreadyStock => Already,
        UpgradeWhy.Busy => Busy,
        _ => No,
    };

    internal static readonly UiText No = UiText.Of(
        ("en", "This container can't be upgraded like that. Nothing was paid."),
        ("de", "Dieser Behälter lässt sich so nicht aufwerten. Es wurde nichts bezahlt."),
        ("fr", "Ce conteneur ne peut pas être amélioré ainsi. Rien n'a été payé."),
        ("es", "Este contenedor no se puede mejorar así. No se ha pagado nada."),
        ("pt", "Este recipiente não pode ser melhorado assim. Nada foi pago."),
        ("it", "Questo contenitore non può essere migliorato così. Non è stato pagato nulla."),
        ("pl", "Tego pojemnika nie można tak ulepszyć. Nic nie zapłacono."),
        ("ru", "Это хранилище нельзя так улучшить. Ничего не потрачено."),
        ("ja", "この容器はその方法では強化できません。素材は消費されていません。"),
        ("ko", "이 보관함은 그렇게 강화할 수 없습니다. 소모된 재료는 없습니다."),
        ("zh", "此容器无法这样升级。未消耗任何材料。"),
        ("zh-tw", "此容器無法這樣升級。未消耗任何材料。"),
        ("uk", "Це сховище не можна так покращити. Нічого не витрачено."),
        ("tr", "Bu kap böyle geliştirilemez. Hiçbir şey ödenmedi."),
        ("th", "ภาชนะนี้อัปเกรดแบบนั้นไม่ได้ ไม่มีการใช้วัสดุ"));

    internal static readonly UiText Busy = UiText.Of(
        ("en", "Another upgrade is in progress. Try again. Nothing was paid."),
        ("de", "Eine andere Aufwertung läuft. Versuche es erneut. Es wurde nichts bezahlt."),
        ("fr", "Une amélioration est en cours. Réessayez. Rien n'a été payé."),
        ("es", "Hay otra mejora en curso. Inténtalo de nuevo. No se ha pagado nada."),
        ("pt", "Outra melhoria está em curso. Tenta novamente. Nada foi pago."),
        ("it", "Un altro potenziamento è in corso. Riprova. Non hai pagato nulla."),
        ("pl", "Trwa inne ulepszenie. Spróbuj ponownie. Nic nie zapłacono."),
        ("ru", "Уже идёт улучшение. Попробуйте снова. Ничего не потрачено."),
        ("ja", "別の強化が進行中です。もう一度お試しください。素材は消費されていません。"),
        ("ko", "다른 업그레이드가 진행 중입니다. 다시 시도하세요. 재료는 소모되지 않았습니다."),
        ("zh", "另一项升级正在进行中。请重试。未消耗任何材料。"),
        ("zh-tw", "另一項升級正在進行中。請重試。未消耗任何材料。"),
        ("uk", "Уже триває покращення. Спробуйте ще раз. Нічого не витрачено."),
        ("tr", "Başka bir yükseltme sürüyor. Tekrar dene. Hiçbir şey ödenmedi."),
        ("th", "กำลังอัปเกรดอยู่ โปรดลองอีกครั้ง ยังไม่ได้ใช้วัสดุ"));

    internal static readonly UiText NoBase = UiText.Of(
        ("en", "This upgrade only works inside a base. Nothing was paid."),
        ("de", "Diese Aufwertung wirkt nur in einer Basis. Es wurde nichts bezahlt."),
        ("fr", "Cette amélioration ne fonctionne que dans une base. Rien n'a été payé."),
        ("es", "Esta mejora solo funciona dentro de una base. No se ha pagado nada."),
        ("pt", "Esta melhoria só funciona dentro de uma base. Nada foi pago."),
        ("it", "Questo miglioramento funziona solo in una base. Non è stato pagato nulla."),
        ("pl", "To ulepszenie działa tylko w bazie. Nic nie zapłacono."),
        ("ru", "Это улучшение работает только на базе. Ничего не потрачено."),
        ("ja", "この強化は拠点の中でのみ有効です。素材は消費されていません。"),
        ("ko", "이 강화는 기지 안에서만 작동합니다. 소모된 재료는 없습니다."),
        ("zh", "此升级仅在基地内有效。未消耗任何材料。"),
        ("zh-tw", "此升級僅在基地內有效。未消耗任何材料。"),
        ("uk", "Це покращення працює лише на базі. Нічого не витрачено."),
        ("tr", "Bu geliştirme yalnızca bir üssün içinde çalışır. Hiçbir şey ödenmedi."),
        ("th", "การอัปเกรดนี้ใช้ได้เฉพาะในฐาน ไม่มีการใช้วัสดุ"));

    internal static readonly UiText Already = UiText.Of(
        ("en", "Crafting stations already use this container. Nothing was paid."),
        ("de", "Werkstätten nutzen diesen Behälter bereits. Es wurde nichts bezahlt."),
        ("fr", "Les ateliers utilisent déjà ce conteneur. Rien n'a été payé."),
        ("es", "Las estaciones de fabricación ya usan este contenedor. No se ha pagado nada."),
        ("pt", "As estações de criação já usam este recipiente. Nada foi pago."),
        ("it", "Le stazioni di creazione usano già questo contenitore. Non è stato pagato nulla."),
        ("pl", "Stacje rzemieślnicze już korzystają z tego pojemnika. Nic nie zapłacono."),
        ("ru", "Мастерские уже используют это хранилище. Ничего не потрачено."),
        ("ja", "この容器はすでに作業台で使われています。素材は消費されていません。"),
        ("ko", "제작대가 이미 이 보관함을 사용합니다. 소모된 재료는 없습니다."),
        ("zh", "制作台已在使用此容器。未消耗任何材料。"),
        ("zh-tw", "製作台已在使用此容器。未消耗任何材料。"),
        ("uk", "Майстерні вже використовують це сховище. Нічого не витрачено."),
        ("tr", "Üretim istasyonları bu kabı zaten kullanıyor. Hiçbir şey ödenmedi."),
        ("th", "สถานีคราฟต์ใช้ภาชนะนี้อยู่แล้ว ไม่มีการใช้วัสดุ"));
}
