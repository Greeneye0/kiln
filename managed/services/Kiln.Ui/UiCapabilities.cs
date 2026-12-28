// SPDX-License-Identifier: MIT
// Kiln.Ui in the capability registry (Kiln.Capabilities; docs/kiln/services/caps.md). Kiln.Ui's windows never throw for a
// missing capability (their calls draw nothing and return null or false), so they have no row of their own: kiln.ui,
// kiln.render and the client's sigdb features answer. Ui.Values (dev.28) throws by the error rule and answers with
// kiln.ui.values' seven sigdb features, lowered here when its table is missing. Reported at the service's start (the first service tick) and at its first use.
// The tables are published also when single hooks failed (kiln.ui and kiln.render install them at their start, before
// they publish): the features those hooks carry are lowered then. ui.world_outline (Ui.World.Outline, 0.2.0-dev.30.3) is
// lowered here without kiln.render, and as service_older with a v1 kiln.render table.
namespace Kiln;

internal static unsafe class UiCaps
{
    /// <summary>kiln.ui's table is here (the core's row).</summary>
    public const string Service = "kiln.ui";

    /// <summary>kiln.render's table is here (the core's row).</summary>
    public const string Render = "kiln.render";

    /// <summary>The client's sigdb features kiln.ui serves.</summary>
    public static readonly string[] Features =
    [
        "ui.screens", "ui.main_menu", "ui.menu_page", "ui.menu_page_sound", "ui.system_menu", "ui.crafting", "ui.error_popup",
        "ui.language", "ui.popups", "ui.item_viewer_popup",
    ];

    /// <summary>kiln.ui.values' sigdb features (in-core, client only): Ui.Values' rows.</summary>
    public static readonly string[] ValueFeatures =
    [
        "ui.values.detail", "ui.values.slot", "ui.values.held", "ui.values.hud", "ui.values.tooltip_lines",
        "ui.slots.inspect", "ui.gemforge.inspect", "ui.gemforge.sources", "ui.tooltip.lines", "ui.tooltip.values", "ui.slots.click",
        "ui.inventory.panels", "ui.slots.tint", "ui.chest.buttons", UiTooltipNative.PerksCapability,
    ];

    internal static readonly ServiceCapRows Rows = new(Service, Report);

    /// <summary>Tests only: stands in for kiln.client's answer to "is this a dedicated server" (null: ask kiln.client).</summary>
    internal static bool? ServerForTests;

    /// <summary>This process is a dedicated server, as kiln.client says (false without kiln.client: a test kit, a tool).
    /// Any thread.</summary>
    internal static bool DedicatedServer => ServerForTests ?? (Client.Available && Client.IsDedicatedServer);

    /// <summary>render.gpu_frames' reason in a dedicated server (its row and <see cref="Kiln.Render.GpuFrames"/>' Detail).</summary>
    internal const string GpuFramesServerText =
        "a dedicated server has no graphics device: the GPU frame clock reads the game client's";

    private static void Report()
    {
        if (UiNative.T == null) ServiceCaps.LowerFeatures(Service, Features);
        else if (UiNative.HasGameUi && !ScreensOn())
            // the hook on the game's UI frame failed: native turns screens, both menus and crafting off together
            foreach (var name in (string[])["ui.screens", "ui.main_menu", "ui.system_menu", "ui.crafting"])
                ServiceCaps.LowerOff(name, CapabilityReason.Faulted,
                    "kiln.ui could not hook the game's UI frame (see kiln.log): no game-UI integration");
        // the game's popup panels for Ui.Inventory's marks (0.2.0-dev.31.9, GitHub issue 117)
        if (UiNative.T != null && UiNative.PopupsSlot == null)
            foreach (var name in (string[])["ui.popups", "ui.item_viewer_popup"])
                ServiceCaps.LowerOff(name, CapabilityReason.ServiceOlder,
                    "kiln.ui has no popups (older than 0.2.0-dev.31.9): Ui.Inventory marks ignore the game's popups");
        else if (UiNative.T != null && UiNative.ReadPopups() is null)
            // the feature resolved but kiln.ui does not read the popups: its link on the builder or the UI frame was refused
            // (kiln.ui answers before its first frame already: popups_install runs in its start). A row sigdb has off stays as it is.
            // The item tooltip (GitHub issue 360) rides on them; a fault of its own tap alone is kiln.ui's report (popups.cpp).
            foreach (var name in (string[])["ui.popups", "ui.item_viewer_popup"])
                ServiceCaps.LowerOff(name, CapabilityReason.Faulted,
                    "kiln.ui could not link the game's popup-panel builder (see kiln.log): Ui.Inventory marks ignore the game's popups");
        if (UiValuesNative.T == null) ServiceCaps.LowerFeatures(UiValuesNative.Service, ValueFeatures);
        else if (UiValuesNative.GemForgeT == null)
            ServiceCaps.LowerOff("ui.gemforge.inspect", CapabilityReason.ServiceOlder,
                "kiln.ui.values has no Gem Forge snapshot table");
        if (UiValuesNative.T != null && UiValuesNative.SourcesT == null)
            ServiceCaps.LowerOff(GemForgeSources.Row, CapabilityReason.ServiceOlder, "kiln.ui.values has no gemforge_sources");
        if (UiValuesNative.T != null && UiValuesNative.TooltipT == null)
            foreach (var name in (string[])[Ui.Tooltip.LinesCapability, Ui.Tooltip.ValuesCapability])
                ServiceCaps.LowerOff(name, CapabilityReason.ServiceOlder, "kiln.ui.values has no native tooltip slots");
        if (UiValuesNative.T != null && UiValuesNative.PerksT == null)
            ServiceCaps.LowerOff(UiTooltipNative.PerksCapability, CapabilityReason.ServiceOlder,
                "kiln.ui.values has no tooltip_perks (older than 0.2.0-dev.33.3): Items.SetPerk's copies keep their tooltip lines");
        if (UiValuesNative.T != null && UiInventoryNative.T == null)
            ServiceCaps.LowerOff(Ui.Inventory.ClickCapability, CapabilityReason.ServiceOlder, "kiln.ui.inventory is not there (an older kiln-core)");
        if (UiValuesNative.T != null && UiInventoryNative.T2 == null)
            ServiceCaps.LowerOff(Ui.Inventory.PanelCapability, CapabilityReason.ServiceOlder,
                "kiln.ui.inventory has no screen_view (v2: an older kiln-core)");
        // Ui.AmmoList (0.2.0-dev.30.6): kiln-tools serves kiln.ui.ammo; without its table neither row can work
        if (UiAmmoNative.T == null)
            ServiceCaps.LowerFeatures(UiAmmoNative.Service, Ui.AmmoList.ListCapability, Ui.AmmoList.PickCapability);
        if (UiItemDetailNative.T == null)
            ServiceCaps.LowerOff(Ui.Values.ItemDetailCapability, CapabilityReason.ServiceOlder, "kiln.ui.item_detail is not available");
        if (UiNativeChest.T == null)
            ServiceCaps.LowerOff(Ui.Inventory.ChestButtonCapability, CapabilityReason.ServiceOlder, "kiln.ui.chest is not available");
        if (UiNativeTints.T == null)
            ServiceCaps.LowerOff(Ui.Inventory.TintCapability, CapabilityReason.ServiceOlder, "kiln.ui.tints is not available");
        // Ui.Confirm (0.2.0-dev.32.2): kiln-core's kiln.ui.confirm; the row itself is the sigdb feature, lowered by kiln-core
        // where the dialog cannot be (another build, a refused hook, a fault)
        if (UiConfirm.T == null)
            ServiceCaps.LowerOff(Ui.ConfirmCapability, CapabilityReason.ServiceOlder, UiConfirm.NoService);
        // Ui.OpenEntityScreen (0.2.0-dev.32.2): kiln-core's kiln.ui.entityscreens; the row itself is the sigdb feature,
        // lowered by kiln-core where it cannot be (another build, a refused hook, a fault)
        if (UiEntityScreens.T == null)
            ServiceCaps.LowerOff(Ui.EntityScreensCapability, CapabilityReason.ServiceOlder, UiEntityScreens.NoService);
        // Ui.OpenEntityScreenSession (0.2.0-dev.32.16, kiln#181): kiln.ui.entityscreens v3; the row itself is the sigdb
        // feature, lowered by kiln-core where the bar cannot be (another build, a refused link, a fault)
        if (UiEntityScreens.T3 == null)
            ServiceCaps.LowerOff(Ui.EntityScreenNavCapability, CapabilityReason.ServiceOlder, UiEntityNav.NoService);
        // Ui.GameHints / Ui.GameCompass (0.2.0-dev.32.13): kiln-core's kiln.ui.gamehud; the rows themselves are the sigdb
        // features, lowered by kiln-core where the bar's hooks or the compass's layout cannot be (another build, a refused hook)
        GameHudNative.ReportRows();
        // Ui.GameScreenRows (0.2.0-dev.32.15): kiln-core's kiln.ui.screenrows; each screen's row is its sigdb feature
        // (ui.screen_rows.<screen>), lowered by kiln-core where its sites cannot be (another build, a refused hook, a fault)
        GameScreenRowsNative.ReportRows();
        DamageNumbersNative.ReportRows();
        EnemyBarsNative.ReportRows();
        PlayerBarsNative.ReportRows();
        NativeUiNative.ReportRows();
        // Collected lines have one production consumer: the overlay's Item details window.
        ServiceCaps.LowerFeatures(Service, "ui.values.tooltip_lines");
        if (!RenderNative.Available)
            ServiceCaps.LowerFeatures(Render, "render.camera", Ui.World.OutlineCapability, Ui.World.OutlineColorsCapability,
                Ui.World.LiveSilhouetteCapability, Kiln.Render.GpuFramesCapability, Kiln.Render.MeshTextureCapability,
                Kiln.Render.FrameCostCapability, Kiln.Render.SecondViewCapability);
        else
        {
            // the GPU frame clock (0.2.0-dev.32.17) is kiln.render v8's; kiln-ui itself lowers the feature when its checks,
            // the character preview's frame link or a sample fail
            if (!RenderNative.HasGpuFrames)
                ServiceCaps.LowerOff(Kiln.Render.GpuFramesCapability, CapabilityReason.ServiceOlder,
                    "kiln.render has no GPU frame clock (older than 0.2.0-dev.32.17)");
            if (RenderNative.ReadStatus() is { Camera: 0 })
                ServiceCaps.LowerOff("render.camera", CapabilityReason.Faulted, "kiln.render's camera hook is off (see kiln.log)");
            // outlines (0.2.0-dev.30.3) are kiln.render v2's; kiln.render itself lowers the feature when its hooks fail
            if (RenderNative.T2 == null)
                ServiceCaps.LowerOff(Ui.World.OutlineCapability, CapabilityReason.ServiceOlder,
                    "kiln.render has no outlines (v1: an older kiln-core)");
            // 1.0: more colours at once and living copies; kiln.render itself lowers the features when their hooks fail
            if (!RenderNative.HasOutlineControls)
                foreach (var row in (string[])[Ui.World.OutlineColorsCapability, Ui.World.LiveSilhouetteCapability])
                    ServiceCaps.LowerOff(row, CapabilityReason.ServiceOlder, "kiln.render is older than 1.0");
            if (!RenderNative.HasPictures)
                foreach (var row in (string[])[Kiln.Render.MeshTextureCapability, Kiln.Render.FrameCostCapability])
                    ServiceCaps.LowerOff(row, CapabilityReason.ServiceOlder, "kiln.render is older than 1.0");
            if (!RenderNative.HasSecondViews)
                ServiceCaps.LowerOff(Kiln.Render.SecondViewCapability, CapabilityReason.ServiceOlder, "kiln.render is older than 1.0");
        }
        // the GPU frame clock in a dedicated server: sigdb has render.gpu_frames on no server build, so the core has no
        // row of it there (it would read as unknown); the row says wrong-side
        if (DedicatedServer)
            ServiceCaps.Report(Kiln.Render.GpuFramesCapability, CapabilityState.Unavailable, CapabilityReason.WrongSide,
                GpuFramesServerText);
        if (RenderNative.HasTextStyles)
            Capabilities.Report("ui.text_styles", CapabilityState.Available);
        else
        {
            var (reason, why) = RenderNative.Available
                ? (CapabilityReason.ServiceOlder, "kiln.render has no text_styled (older than 0.2.0-dev.32.2)")
                : ServiceCaps.MissingService(Render, "kiln.render is not here");
            Capabilities.Report("ui.text_styles", CapabilityState.Unavailable, reason, why);
        }
        ReportThroughWalls();
        ReportToolInput();
        ReportMeshSilhouettes();
        ReportLiveSilhouettes();
        ReportShapeOutlines();
        ReportCharacterPreview();
        ReportRenderTextures();
        ReportTextureUploads();
        ReportWorldFaces();
    }

    /// <summary>ui.world_outline.through_walls (0.2.0-dev.30.5): Kiln.Ui's own row for OutlineOptions.ThroughWalls. Kiln.Ui draws
    /// the silhouette, so it needs the outline itself, kiln.render v3 (the entity's position), the camera and kiln.ui's
    /// overlay.</summary>
    internal static (bool Ok, CapabilityReason Reason, string Why) ThroughWallsState()
    {
        if (UiNative.T == null) return Off(ServiceCaps.MissingService(Service, "kiln.ui (Kiln's overlay) is not here"));
        if (UiNative.T->Status != null && UiNative.DrawingOffReason is { } drawingOff)
            return (false, CapabilityReason.Faulted, drawingOff);
        if (!RenderNative.Available) return Off(ServiceCaps.MissingService(Render, "kiln.render is not here"));
        if (!Capabilities.Is(Ui.World.OutlineCapability))
            return (false, CapabilityReason.ServiceOlder, $"outlines are off: {Capabilities.Why(Ui.World.OutlineCapability)}");
        if (!RenderNative.HasThroughWalls)
            return (false, CapabilityReason.ServiceOlder, "kiln.render has no through-walls positions (v2: an older kiln-ui.dll)");
        if (!Capabilities.Is("render.camera"))
            return (false, CapabilityReason.ServiceOlder, $"the camera is not known: {Capabilities.Why("render.camera")}");
        return (true, CapabilityReason.None, "");
    }

    /// <summary>ui.tool_input (Kiln.ToolInput, 0.2.0-dev.32.16): kiln.ui.input (presses a session owns), the game's screens
    /// (a menu ends a session) and a game client. Hotbar and HoldActions need kiln-core's client.actionbar_hold and
    /// client.game_input as well; ToolInput.Begin names those rows itself.</summary>
    private static void ReportToolInput()
    {
        var (ok, reason, why) = ToolInput.State();
        Capabilities.Report(ToolInput.Capability, ok ? CapabilityState.Available : CapabilityState.Unavailable, reason, why);
    }

    private static void ReportThroughWalls()
    {
        var (ok, reason, why) = ThroughWallsState();
        Capabilities.Report(Ui.World.ThroughWallsCapability, ok ? CapabilityState.Available : CapabilityState.Unavailable, reason, why);
    }

    /// <summary>ui.world_outline.mesh (0.2.0-dev.32.13): the sigdb feature (where a render instance keeps its model and pose)
    /// is lowered here when the through-walls silhouette cannot draw, kiln.render has no shapes (v5), kiln.render's shape
    /// status says they are off (kiln.types lacks a layout it reads) or Kiln.Ui cannot read the model's layout.</summary>
    internal static (bool Ok, CapabilityReason Reason, string Why) MeshSilhouettesState()
    {
        if (!Capabilities.Is(Ui.World.ThroughWallsCapability))
            return (false, CapabilityReason.ServiceOlder,
                $"through-walls silhouettes are off: {Capabilities.Why(Ui.World.ThroughWallsCapability)}");
        if (!RenderNative.HasShapes)
            return (false, CapabilityReason.ServiceOlder, "kiln.render has no mesh shapes (older than 0.2.0-dev.32.13)");
        var (ok, why) = RenderNative.ReadShapeStatus();
        if (!ok) return (false, CapabilityReason.SymbolMissing, why);
        if (MeshShapes.Layout(out var layoutWhy) == null) return (false, CapabilityReason.SymbolMissing, layoutWhy);
        return (true, CapabilityReason.None, "");
    }

    private static void ReportMeshSilhouettes()
    {
        if (!Capabilities.Is(Ui.World.MeshSilhouetteCapability)) return;  // sigdb has it off (or no client): stays as it is
        var (ok, reason, why) = MeshSilhouettesState();
        if (!ok) ServiceCaps.LowerOff(Ui.World.MeshSilhouetteCapability, reason, why);
    }

    // ui.world_outline.live (1.0): the sigdb feature, off here when the outline through walls it belongs to is off.
    private static void ReportLiveSilhouettes()
    {
        if (DedicatedServer)
        {
            // A server's sigdb has no rows for either client feature, so LowerFeatures alone cannot give the reason.
            foreach (var name in new[] { Ui.World.OutlineColorsCapability, Ui.World.LiveSilhouetteCapability })
                ServiceCaps.Report(name, CapabilityState.Unavailable, CapabilityReason.WrongSide,
                    "outlines are drawn in the game client");
            return;
        }
        if (!Capabilities.Is(Ui.World.LiveSilhouetteCapability)) return;
        var (ok, reason, why) = ThroughWallsState();
        if (!ok) ServiceCaps.LowerOff(Ui.World.LiveSilhouetteCapability, reason, why);
    }

    /// <summary>ui.world_outline.shape (1.0): Kiln.Ui's own row for Ui.World.ShapeOutline. Kiln.Ui reads and draws the shape:
    /// kiln.ui's overlay, kiln.render's camera and lines, the game's resources and kiln.types' layout of a model. No outline
    /// hook, so it can be on where outlines are off.</summary>
    internal static (bool Ok, CapabilityReason Reason, string Why) ShapeOutlinesState()
    {
        if (DedicatedServer) return (false, CapabilityReason.WrongSide, "shapes are drawn in the game client");
        if (UiNative.T == null) return Off(ServiceCaps.MissingService(Service, "kiln.ui (Kiln's overlay) is not here"));
        if (UiNative.T->Status != null && UiNative.DrawingOffReason is { } drawingOff)
            return (false, CapabilityReason.Faulted, drawingOff);
        if (!RenderNative.Available) return Off(ServiceCaps.MissingService(Render, "kiln.render is not here"));
        if (!Capabilities.Is("render.camera"))
            return (false, CapabilityReason.ServiceOlder, $"the camera is not known: {Capabilities.Why("render.camera")}");
        if (!ResourceStore.Available)
            return (false, CapabilityReason.ServiceOlder, $"the game's models can't be read: {Capabilities.Why(ResourceStore.ResourcesRow)}");
        if (MeshShapes.Layout(out var layoutWhy) == null) return (false, CapabilityReason.SymbolMissing, layoutWhy);
        return (true, CapabilityReason.None, "");
    }

    private static void ReportShapeOutlines()
    {
        var (ok, reason, why) = ShapeOutlinesState();
        Capabilities.Report(Ui.World.ShapeOutlineCapability, ok ? CapabilityState.Available : CapabilityState.Unavailable, reason, why);
    }

    // ui.character_preview (0.2.0-dev.32.2): kiln.preview's status says whether this build has the backend (installed) and,
    // in its detail, why not or that it faulted this session. kiln-ui reports the same row natively: pending until its
    // overlay draws with Vulkan on the game's device, unavailable with the reason otherwise; the worst report is shown.
    private static void ReportCharacterPreview()
    {
        var status = PreviewNative.ReadStatus();
        var installed = status is { Installed: not 0 };
        var detail = status is { } s ? PreviewNative.DetailOf(in s) : "kiln.preview is missing or incomplete";
        void Report(string key)
        {
            if (installed && string.IsNullOrEmpty(detail))
                Capabilities.Report(key, CapabilityState.Available, CapabilityReason.None, "");
            else if (installed)
                Capabilities.Report(key, CapabilityState.Unavailable, CapabilityReason.Faulted, detail);
            else if (status is null)  // no kiln.preview table: on a dedicated server its row says it is the client's
            {
                var (reason, why) = ServiceCaps.MissingService(PreviewNative.Service, detail);
                Capabilities.Report(key, CapabilityState.Unavailable, reason, why);
            }
            else
                Capabilities.Report(key, CapabilityState.Unavailable, CapabilityReason.ServiceMissing,
                    string.IsNullOrEmpty(detail) ? PreviewNative.NoBackend : detail);
        }
        Report(Ui.CharacterPreviewCapability);
        if (status is not null && !PreviewNative.HasEntity(PreviewNative.T))
            Capabilities.Report(Ui.CharacterPreviewEntityCapability, CapabilityState.Unavailable, CapabilityReason.ServiceOlder,
                "kiln.preview has no equipped character preview slot");
        else Report(Ui.CharacterPreviewEntityCapability);
    }

    // ui.render_texture and ui.world_image (0.2.0-dev.32.14): kiln.render v6's tail with Kiln's overlay. kiln-ui reports
    // ui.render_texture natively too (pending until its overlay draws with Vulkan on the game's device, unavailable with the
    // reason otherwise: a server, the overlay off, a swapchain that cannot be copied); the worst report is shown.
    internal static (bool Ok, CapabilityReason Reason, string Why) RenderTexturesState()
    {
        if (UiNative.T == null) return Off(ServiceCaps.MissingService(Service, "kiln.ui (Kiln's overlay) is not here"));
        if (!RenderNative.Available) return Off(ServiceCaps.MissingService(Render, "kiln.render is not here"));
        if (!RenderNative.HasImageQuad)
            return (false, CapabilityReason.ServiceOlder, "kiln.render has no image_quad and render textures (older than 0.2.0-dev.32.14)");
        return (true, CapabilityReason.None, "");
    }

    private static void ReportRenderTextures()
    {
        var (ok, reason, why) = RenderTexturesState();
        Capabilities.Report(Kiln.Render.TextureCapability, ok ? CapabilityState.Available : CapabilityState.Unavailable, reason, why);
        if (ok && UiNative.T->Status != null && UiNative.DrawingOffReason is { } drawingOff)
            (ok, reason, why) = (false, CapabilityReason.Faulted, drawingOff);
        Capabilities.Report(Kiln.Render.WorldImageCapability, ok ? CapabilityState.Available : CapabilityState.Unavailable, reason, why);
    }

    // ui.render_texture_upload (1.0, kiln#440): kiln.render's functions for a mod's own picture. kiln-ui reports the row
    // too (pending until its overlay draws with Vulkan on the game's device; the game's own picture is not needed for it),
    // and the worst report is shown. Here: the row without kiln.render, and with one older than 1.0.
    internal static (bool Ok, CapabilityReason Reason, string Why) RenderTextureUploadsState()
    {
        if (!RenderNative.Available)
            return Off(UiNative.T == null ? ServiceCaps.MissingService(Service, "kiln.ui (Kiln's overlay) is not here")
                : ServiceCaps.MissingService(Render, "kiln.render is not here"));
        if (!RenderNative.HasTextureUpload)
            return (false, CapabilityReason.ServiceOlder, "kiln.render takes no pictures from mods (older than 0.2.0-dev.33.42)");
        return (true, CapabilityReason.None, "");
    }

    private static void ReportTextureUploads()
    {
        var (ok, reason, why) = RenderTextureUploadsState();
        Capabilities.Report(Kiln.Render.TextureUploadCapability, ok ? CapabilityState.Available : CapabilityState.Unavailable, reason, why);
    }

    // ui.world_faces and ui.world_faces.depth (0.2.0-dev.32.16): kiln.render v7's tail with Kiln's overlay. kiln-ui reports
    // ui.world_faces natively too (pending until its overlay draws with Vulkan on the game's device, unavailable with the
    // reason otherwise) and lowers the depth's sigdb feature when its layout check, a link or the tap fails; the worst
    // report is shown. Here: the row without the table, and the feature lowered when the table is missing.
    internal static (bool Ok, CapabilityReason Reason, string Why) WorldFacesState()
    {
        if (UiNative.T == null) return Off(ServiceCaps.MissingService(Service, "kiln.ui (Kiln's overlay) is not here"));
        if (!RenderNative.Available) return Off(ServiceCaps.MissingService(Render, "kiln.render is not here"));
        if (!RenderNative.HasFaces)
            return (false, CapabilityReason.ServiceOlder, "kiln.render has no world faces (older than 0.2.0-dev.32.16)");
        return (true, CapabilityReason.None, "");
    }

    private static void ReportWorldFaces()
    {
        var (ok, reason, why) = WorldFacesState();
        Capabilities.Report(Kiln.Render.FacesCapability, ok ? CapabilityState.Available : CapabilityState.Unavailable, reason, why);
        if (!ok && Capabilities.Is(Kiln.Render.FaceDepthCapability))  // sigdb has it on, but nothing here can use it
            ServiceCaps.LowerOff(Kiln.Render.FaceDepthCapability, reason, why);
    }

    // A state check's answer for a service that is not here: service-missing, or wrong-side where the service's own row says
    // it is the other side's (a client-only service on a dedicated server: ServiceCaps.MissingService).
    private static (bool Ok, CapabilityReason Reason, string Why) Off((CapabilityReason Reason, string Why) missing) =>
        (false, missing.Reason, missing.Why);

    // kiln.ui's screen answers "unavailable" exactly when the game-UI integration is off (feature or frame hook)
    private static bool ScreensOn()
    {
        UiNative.Screen s = default;
        s.Size = (uint)sizeof(UiNative.Screen);
        return UiNative.T->GetScreen != null && UiNative.T->GetScreen(&s) == UiNative.Ok;
    }
}
