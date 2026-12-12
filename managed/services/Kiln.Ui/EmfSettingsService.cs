// SPDX-License-Identifier: MIT
// kiln-emf's private service "kiln.emf.settings" v1 (native/plugins/emf/src/settings_service.h has the table and the codes):
// how the Settings page and the Keys page set and read an EMF mod's settings in the running game without
// <game>/emf/commands.txt and the ini files. The table is private to kiln-emf and Kiln.Ui, like kiln.set.ui (SetTools.cs).
// A kiln-emf without it, or a table that is too small: Find() answers null and EmfSettingsStore takes the command file as before.
// Threads: set and get may be called from any thread (kiln-emf locks its own store); generation() is a lock-free read.
using System.Runtime.InteropServices;
using System.Text;

namespace Kiln;

/// <summary>What the page needs of kiln-emf's settings, as one seam (tests have a fake; <see cref="EmfSettingsNative"/> is the table).</summary>
internal interface IEmfSettingsService
{
    /// <summary>Sets one value (stored form) by kiln-emf's rules. The native result: 0 or a code of <see cref="EmfSettingsNative"/>;
    /// <paramref name="why"/> is kiln-emf's English reason, for the log only.</summary>
    int Set(string mod, string key, string value, out string why);

    /// <summary>The value kiln-emf holds now, in stored form (an empty one too); false when it has none (no such mod or setting).</summary>
    bool TryGet(string mod, string key, out string value);

    /// <summary>Goes up whenever a stored value changes or a setting is declared. Cheap, no lock: any frame may ask.</summary>
    uint Generation { get; }
}

/// <summary>The table of kiln.emf.settings v1 and the codes of its answers (settings_service.h).</summary>
internal static unsafe class EmfSettingsNative
{
    // KilnResult
    internal const int Ok = 0, InvalidArgument = 1, NotFound = 2, Unavailable = 3, BufferTooSmall = 5;

    // the service's own codes (KILN_EMF_SETTINGS_ERR_*)
    internal const int NotNumber = 200, NotWhole = 201, BelowMin = 202, AboveMax = 203, OutOfRange = 204, NotSwitch = 205,
        NotChoice = 206, NotOption = 207, NotColor = 208, LineBreak = 209, TooLong = 210, NoSuchSetting = 211, SwitchKey = 212;

    [StructLayout(LayoutKind.Sequential)]
    internal struct Table
    {
        public ServiceHeader Header;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, NativeStr, byte*, uint, int> Set;
        public delegate* unmanaged[Cdecl]<NativeStr, NativeStr, byte*, uint, uint*, int> Get;
        public delegate* unmanaged[Cdecl]<uint> Generation;
    }

    /// <summary>The table's functions, or null when the table is missing, older or has a slot empty (as SetTools.Open checks its table).</summary>
    internal static IEmfSettingsService? Of(Table* table) =>
        table is null || table->Header.Size < (uint)sizeof(Table) || table->Header.Version < 1
        || table->Set == null || table->Get == null || table->Generation == null ? null : new Native(table);

    /// <summary>A kiln-emf that registered the service, else null. A table found is kept (it lives as long as the process); a miss is
    /// asked again after a few seconds (kiln-emf may start after Kiln.Ui does), not every frame.</summary>
    internal static IEmfSettingsService? Find()
    {
        var now = Environment.TickCount64;
        lock (Gate)
        {
            if (_found is not null) return _found;
            if (_missAt != long.MinValue && now - _missAt < RetryMs) return null;
            _missAt = now;
            try { _found = Of(Services.Get<Table>("kiln.emf.settings", 1)); }
            catch (Exception) { _found = null; }  // no backend: no service
            return _found;
        }
    }

    internal const long RetryMs = 5000;
    private static readonly object Gate = new();
    private static IEmfSettingsService? _found;
    private static long _missAt = long.MinValue;

    internal static void ResetForTests()
    {
        lock (Gate)
        {
            _found = null;
            _missAt = long.MinValue;
        }
    }

    private sealed class Native(Table* table) : IEmfSettingsService
    {
        private readonly Table* _t = table;

        public uint Generation => _t->Generation();

        public int Set(string mod, string key, string value, out string why)
        {
            var buf = new byte[256];
            int code;
            fixed (byte* p = buf) code = _t->Set(Utf8.Of(mod), Utf8.Of(key), Utf8.Of(value), p, (uint)buf.Length);
            var n = Array.IndexOf(buf, (byte)0);
            why = Encoding.UTF8.GetString(buf, 0, n < 0 ? buf.Length : n);
            return code;
        }

        public bool TryGet(string mod, string key, out string value)
        {
            value = "";
            var buf = new byte[256];
            for (var attempt = 0; attempt < 3; attempt++)
            {
                uint len = 0;
                int code;
                fixed (byte* p = buf) code = _t->Get(Utf8.Of(mod), Utf8.Of(key), p, (uint)buf.Length, &len);
                if (code == Ok)
                {
                    value = Encoding.UTF8.GetString(buf, 0, (int)Math.Min(len, (uint)buf.Length));
                    return true;
                }
                if (code != BufferTooSmall || len > 1 << 20) return false;
                buf = new byte[len];  // the value changed to a longer one meanwhile: another round
            }
            return false;
        }
    }
}

/// <summary>A refusal of <see cref="IEmfSettingsService.Set"/> in the player's words (the keys under emf.settings).</summary>
internal static class EmfSettingsRefusal
{
    /// <summary>The text for <paramref name="code"/>. <paramref name="def"/> gives the number a minimum or maximum names;
    /// <paramref name="why"/> (kiln-emf's English reason) is shown only for a code this does not know.</summary>
    public static string Text(int code, EmfSettingDef? def, string why) => code switch
    {
        EmfSettingsNative.InvalidArgument => KilnText.T("emf.settings.why_argument"),
        EmfSettingsNative.NotFound => KilnText.T("emf.settings.why_unknown_mod"),
        EmfSettingsNative.Unavailable => KilnText.T("emf.settings.locked"),
        EmfSettingsNative.NotNumber => KilnText.T("emf.settings.why_number"),
        EmfSettingsNative.NotWhole => KilnText.T("emf.settings.why_whole"),
        EmfSettingsNative.BelowMin => KilnText.T("emf.settings.why_min", ("min", def?.Min is { } lo ? EmfSettingRules.Format(lo, def.Whole) : Tail(why))),
        EmfSettingsNative.AboveMax => KilnText.T("emf.settings.why_max", ("max", def?.Max is { } hi ? EmfSettingRules.Format(hi, def.Whole) : Tail(why))),
        EmfSettingsNative.OutOfRange => KilnText.T("emf.settings.why_range"),
        EmfSettingsNative.NotSwitch => KilnText.T("emf.settings.why_switch"),
        EmfSettingsNative.NotChoice => KilnText.T("emf.settings.why_choice"),
        EmfSettingsNative.NotOption => KilnText.T("emf.settings.why_option"),
        EmfSettingsNative.NotColor => KilnText.T("emf.settings.why_color"),
        EmfSettingsNative.LineBreak => KilnText.T("emf.settings.why_breaks"),
        EmfSettingsNative.TooLong => KilnText.T("emf.settings.why_long"),
        EmfSettingsNative.NoSuchSetting => KilnText.T("emf.settings.why_no_setting"),
        EmfSettingsNative.SwitchKey => KilnText.T("emf.settings.why_switch_key"),
        _ => KilnText.T("emf.settings.why_other", ("why", why.Length > 0 ? why : "#" + code)),
    };

    // "below the minimum 1": the number kiln-emf names, when the page has no definition to read it from
    private static string Tail(string why) => why.LastIndexOf(' ') is var at and >= 0 ? why[(at + 1)..] : why;
}
