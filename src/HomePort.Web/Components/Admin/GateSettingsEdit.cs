using System.Net;
using HomePort.Web.Gate;
using HomePort.Web.Gate.Proxy;

namespace HomePort.Web.Components.Admin;

/// <summary>
/// The settings cards on Admin > Gate as edited (the switch, the LAN networks, the app domain and the bar style new apps
/// from tabs start with) next to what is saved. The page reads the
/// settings again after every change; <see cref="Load"/> then keeps what was typed and not saved yet, read at that moment
/// so that typing while the database was read counts too.
/// </summary>
internal sealed class GateSettingsEdit
{
    private bool _loaded;

    public bool ProxyEnabled { get; set; }

    public string? Lan { get; set; }

    /// <summary><c>gate.appDomain</c> as typed; empty means HomePort's own host.</summary>
    public string? AppDomain { get; set; }

    public Data.GateBarStyle BarStyle { get; set; }

    /// <summary>Where the apps are reached (<see cref="GateSettings.AppPort"/>): the one in use while nobody chose.</summary>
    public GateAppPort AppPort { get; set; }

    public GateAppPort SavedAppPort { get; private set; }

    public bool AppPortDirty => AppPort != SavedAppPort;

    public string SavedAppDomain { get; private set; } = string.Empty;

    public Data.GateBarStyle SavedBarStyle { get; private set; }

    /// <summary>The app domain or bar style differ from what is saved.</summary>
    public bool AddressesDirty => (AppDomain ?? string.Empty).Trim() != SavedAppDomain || BarStyle != SavedBarStyle;

    public bool SavedProxyEnabled { get; private set; }

    /// <summary>The saved LAN networks, one a line, as the field shows them.</summary>
    public string SavedLan { get; private set; } = string.Empty;

    /// <summary>The saved LAN networks the gate uses (an app without its own uses these).</summary>
    public IReadOnlyList<IPNetwork> SavedNetworks { get; private set; } = [];

    /// <summary>The card differs from what is saved (the unsaved-changes bar shows).</summary>
    public bool IsDirty => ProxyEnabled != SavedProxyEnabled || (Lan ?? string.Empty) != SavedLan || AddressesDirty || AppPortDirty;

    /// <summary>
    /// Takes <paramref name="saved"/>, just read. With <paramref name="keepEdits"/> (a reload for another change), a field
    /// that differs from what was saved before keeps its typed value; otherwise (first load, Save, Discard) the saved
    /// values replace what's in the card.
    /// </summary>
    public void Load(GateSettings saved, bool keepEdits)
    {
        var (editedProxy, editedLan, savedProxy, savedLan) = (ProxyEnabled, Lan, SavedProxyEnabled, SavedLan);
        var (editedDomain, editedStyle, savedDomain, savedStyle) = (AppDomain, BarStyle, SavedAppDomain, SavedBarStyle);
        var (editedPort, savedPort) = (AppPort, SavedAppPort);
        var keep = keepEdits && _loaded;
        SavedProxyEnabled = saved.ProxyEnabled;
        SavedLan = string.Join(Environment.NewLine, saved.LanNetworks);
        SavedNetworks = GateRules.ParseNetworks(saved.LanNetworks).Networks;
        ProxyEnabled = keep ? FormSnapshot.KeepEdited(editedProxy, savedProxy, SavedProxyEnabled) : SavedProxyEnabled;
        Lan = keep ? FormSnapshot.KeepEdited(editedLan, savedLan, SavedLan) : SavedLan;
        SavedAppDomain = saved.AppDomain ?? string.Empty;
        SavedBarStyle = saved.BarStyle;
        AppDomain = keep ? FormSnapshot.KeepEdited(editedDomain, savedDomain, SavedAppDomain) : SavedAppDomain;
        BarStyle = keep ? FormSnapshot.KeepEdited(editedStyle, savedStyle, SavedBarStyle) : SavedBarStyle;
        SavedAppPort = saved.AppPort ?? GateAppPort.Standard;
        AppPort = keep ? FormSnapshot.KeepEdited(editedPort, savedPort, SavedAppPort) : SavedAppPort;
        _loaded = true;
    }
}
