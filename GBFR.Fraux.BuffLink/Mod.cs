using System.Diagnostics;
using Reloaded.Hooks.Definitions;
using Reloaded.Hooks.Definitions.X64;
using Reloaded.Hooks.ReloadedII.Interfaces;
using Reloaded.Mod.Interfaces;
using Reloaded.Mod.Interfaces.Internal;

namespace GBFR.Fraux.BuffLink;

/// <summary>
/// Fraux "Awakening: Upright/Reversed" master type (◆◆◆):
/// when the game grants Upright+ (status 121) it also grants Reversed (120),
/// and when it grants Reversed+ (status 122) it also grants Upright (119).
/// Value and duration of the extra buff are read from the ◆◆ master-type entry,
/// exactly like the game's own code path for the normal buffs does.
/// </summary>
public sealed unsafe class Mod : IMod
{
    private const string Tag = "[Fraux.BuffLink]";

    // Status ids from system/table/status.tbl (mspl2800_01..04).
    private const int StatusUpright = 119;      // 正位強化 (stun)
    private const int StatusReversed = 120;     // 逆位強化 (attack)
    private const int StatusUprightPlus = 121;  // 正位強化+
    private const int StatusReversedPlus = 122; // 逆位強化+

    private const int MasterEntrySize = 0x30;
    private const int MasterTypeNormalBuffs = 2;   // ◆◆ entry of the tree
    private const float ValueScale = 0.01f;        // game multiplies the % by 0.01

    [Function(CallingConventions.Microsoft)]
    public delegate nint AddStatusFn(
        nint statusComponent, nint outHandle, int statusId, nint owner,
        float duration, int unk6, int unk7, nint paramBegin, nint paramEnd,
        byte flag10, byte flag11, byte flag12, byte flag13, byte flag14, byte flag15);

    [Function(CallingConventions.Microsoft)]
    public delegate nint FrauxPlusFn(nint self, nint arg2, byte doGrant);

    private ILogger? _logger;
    private IHook<AddStatusFn>? _addStatusHook;
    private IHook<FrauxPlusFn>? _uprightPlusHook;
    private IHook<FrauxPlusFn>? _reversedPlusHook;

    private int _countOffset;
    private int _arrayOffset;
    private int _triggerLogCount;

    [ThreadStatic] private static nint t_frauxSelf;

    // Keep delegates alive.
    private AddStatusFn? _addStatusImpl;
    private FrauxPlusFn? _uprightImpl;
    private FrauxPlusFn? _reversedImpl;

    public void Start(IModLoaderV1 loaderApi) => Init((IModLoader)loaderApi);
    public void StartEx(IModLoaderV1 loaderApi, IModConfigV1 _) => Init((IModLoader)loaderApi);

    private void Init(IModLoader loader)
    {
        _logger = (ILogger)loader.GetLogger();
        try
        {
            if (loader.GetController<Reloaded.Hooks.ReloadedII.Interfaces.IReloadedHooks>() is not { } controller ||
                !controller.TryGetTarget(out var hooks))
            {
                Log("reloaded.sharedlib.hooks is not available; mod disabled.");
                return;
            }

            var module = Process.GetCurrentProcess().MainModule!;
            var baseAddr = (byte*)module.BaseAddress;
            if (!TryGetTextSection(baseAddr, out var text, out var textSize))
            {
                Log("could not read .text section; mod disabled.");
                return;
            }

            if (!TryLocatePlusFunction(text, textSize, StatusUprightPlus, out var upFn, out var addStatus1, out var countOff, out var arrOff) ||
                !TryLocatePlusFunction(text, textSize, StatusReversedPlus, out var revFn, out var addStatus2, out _, out _) ||
                addStatus1 != addStatus2)
            {
                Log("game code not recognised (game updated?). Mod disabled, nothing was hooked.");
                return;
            }

            _countOffset = countOff;
            _arrayOffset = arrOff;

            _addStatusImpl = AddStatusImpl;
            _uprightImpl = UprightPlusImpl;
            _reversedImpl = ReversedPlusImpl;

            _addStatusHook = hooks.CreateHook(_addStatusImpl, (long)addStatus1).Activate();
            _uprightPlusHook = hooks.CreateHook(_uprightImpl, (long)upFn).Activate();
            _reversedPlusHook = hooks.CreateHook(_reversedImpl, (long)revFn).Activate();

            Log($"ready. AddStatus=+0x{(long)addStatus1 - (long)baseAddr:X} " +
                $"Upright+=+0x{(long)upFn - (long)baseAddr:X} Reversed+=+0x{(long)revFn - (long)baseAddr:X} " +
                $"master entries @+0x{arrOff:X} (count @+0x{countOff:X})");
        }
        catch (Exception ex)
        {
            Log($"init failed: {ex}");
        }
    }

    // ---- hooks -------------------------------------------------------------

    private nint UprightPlusImpl(nint self, nint arg2, byte doGrant)
    {
        var prev = t_frauxSelf;
        t_frauxSelf = self;
        try { return _uprightPlusHook!.OriginalFunction(self, arg2, doGrant); }
        finally { t_frauxSelf = prev; }
    }

    private nint ReversedPlusImpl(nint self, nint arg2, byte doGrant)
    {
        var prev = t_frauxSelf;
        t_frauxSelf = self;
        try { return _reversedPlusHook!.OriginalFunction(self, arg2, doGrant); }
        finally { t_frauxSelf = prev; }
    }

    private nint AddStatusImpl(
        nint comp, nint outHandle, int statusId, nint owner, float duration, int unk6, int unk7,
        nint paramBegin, nint paramEnd, byte f10, byte f11, byte f12, byte f13, byte f14, byte f15)
    {
        var result = _addStatusHook!.OriginalFunction(
            comp, outHandle, statusId, owner, duration, unk6, unk7, paramBegin, paramEnd,
            f10, f11, f12, f13, f14, f15);

        var self = t_frauxSelf;
        if (self != 0 && (statusId == StatusUprightPlus || statusId == StatusReversedPlus))
        {
            t_frauxSelf = 0; // only once per grant
            GrantOpposite(self, comp, owner, statusId);
        }
        return result;
    }

    private void GrantOpposite(nint self, nint comp, nint owner, int plusId)
    {
        long count = *(long*)(self + _countOffset);
        if (count <= 0 || count > 64)
            return;

        var entries = (byte*)(self + _arrayOffset);
        float* values = null;
        for (long i = 0; i < count; i++)
        {
            var entry = entries + i * MasterEntrySize;
            if (*(int*)(entry + 4) == MasterTypeNormalBuffs)
            {
                values = (float*)(entry + 8);
                break;
            }
        }
        if (values == null)
            return;

        int id;
        float value, seconds;
        if (plusId == StatusUprightPlus)
        {
            id = StatusReversed; value = values[2]; seconds = values[3];
        }
        else
        {
            id = StatusUpright; value = values[0]; seconds = values[1];
        }
        if (seconds <= 0)
            return;

        // Same argument layout the game uses for the normal buffs.
        byte* param = stackalloc byte[16];
        new Span<byte>(param, 16).Clear();
        *(float*)param = value * ValueScale;
        param[4] = 3;

        byte* outBuf = stackalloc byte[0x80];
        new Span<byte>(outBuf, 0x80).Clear();

        _addStatusHook!.OriginalFunction(
            comp, (nint)outBuf, id, owner, seconds, 0x2AF8, 0,
            (nint)param, (nint)(param + 8), 0, 0, 1, 0, 0, 0);

        if (_triggerLogCount < 5)
        {
            _triggerLogCount++;
            Log($"{(plusId == StatusUprightPlus ? "正位強化+" : "逆位強化+")} → 追加 " +
                $"{(id == StatusReversed ? "逆位強化" : "正位強化")} ({value}%, {seconds}s)");
        }
    }

    // ---- signature scanning ---------------------------------------------------

    private static bool TryGetTextSection(byte* baseAddr, out byte* text, out int size)
    {
        text = null; size = 0;
        int peOff = *(int*)(baseAddr + 0x3C);
        byte* nt = baseAddr + peOff;
        if (*(uint*)nt != 0x00004550) return false; // "PE\0\0"
        ushort sections = *(ushort*)(nt + 6);
        ushort optSize = *(ushort*)(nt + 20);
        byte* sec = nt + 24 + optSize;
        for (int i = 0; i < sections; i++, sec += 40)
        {
            if (sec[0] == '.' && sec[1] == 't' && sec[2] == 'e' && sec[3] == 'x' && sec[4] == 't')
            {
                size = *(int*)(sec + 8);
                text = baseAddr + *(uint*)(sec + 12);
                return size > 0;
            }
        }
        return false;
    }

    // 41 B8 <id> 00 00 00 E8 ?? ?? ?? ?? 48 8D 8E ?? ?? ?? ?? 48 8B 86 ?? ?? ?? ?? FF 90 B8 00 00 00
    private static bool TryLocatePlusFunction(
        byte* text, int size, int statusId,
        out nint function, out nint addStatus, out int countOff, out int arrOff)
    {
        function = 0; addStatus = 0; countOff = 0; arrOff = 0;
        var span = new ReadOnlySpan<byte>(text, size);
        ReadOnlySpan<byte> anchor = stackalloc byte[] { 0x41, 0xB8, (byte)statusId, 0x00, 0x00, 0x00, 0xE8 };
        ReadOnlySpan<byte> prologue = stackalloc byte[] { 0x56, 0x48, 0x81, 0xEC, 0x90, 0x00, 0x00, 0x00, 0x45, 0x84, 0xC0 };

        int found = -1, matches = 0, pos = 0;
        while (pos < size)
        {
            int idx = span.Slice(pos).IndexOf(anchor);
            if (idx < 0) break;
            int at = pos + idx;
            pos = at + 1;
            if (at + 31 > size) break;
            if (text[at + 11] == 0x48 && text[at + 12] == 0x8D && text[at + 13] == 0x8E &&
                text[at + 18] == 0x48 && text[at + 19] == 0x8B && text[at + 20] == 0x86 &&
                text[at + 25] == 0xFF && text[at + 26] == 0x90 && text[at + 27] == 0xB8 &&
                text[at + 28] == 0x00 && text[at + 29] == 0x00 && text[at + 30] == 0x00)
            {
                found = at; matches++;
            }
        }
        if (matches != 1) return false;

        int searchFrom = Math.Max(0, found - 0x200);
        int start = span.Slice(searchFrom, found - searchFrom).LastIndexOf(prologue);
        if (start < 0) return false;
        start += searchFrom;

        var body = span.Slice(start, found - start);
        ReadOnlySpan<byte> movRcxRsi = stackalloc byte[] { 0x48, 0x8B, 0x8E };
        ReadOnlySpan<byte> leaRaxRsi = stackalloc byte[] { 0x48, 0x8D, 0x86 };
        int c = body.IndexOf(movRcxRsi), a = body.IndexOf(leaRaxRsi);
        if (c < 0 || a < 0) return false;
        countOff = *(int*)(text + start + c + 3);
        arrOff = *(int*)(text + start + a + 3);
        if (arrOff - countOff != 8) return false;

        int callAt = found + 6;
        addStatus = (nint)(text + callAt + 5 + *(int*)(text + callAt + 1));
        function = (nint)(text + start);
        return true;
    }

    private void Log(string message) => _logger?.WriteLine($"{Tag} {message}");

    // ---- IMod ---------------------------------------------------------------
    public void Suspend() { }
    public void Resume() { }
    public void Unload() { }
    public bool CanUnload() => false;
    public bool CanSuspend() => false;
    public Action Disposing { get; } = () => { };
}
