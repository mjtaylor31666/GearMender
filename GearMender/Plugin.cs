using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Configuration;
using Dalamud.Game.Command;
using Dalamud.Interface.Windowing;
using Dalamud.IoC;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace GearMender;

[Serializable]
public sealed class Settings : IPluginConfiguration
{
    public int Version { get; set; } = 1;
    public bool AutoRepair { get; set; }
    public int Threshold { get; set; } = 25;
    public int MaxTeleportGil { get; set; } = 1500;
    public int MaxRepairGil { get; set; } = 30000;
    public bool AllowTeleport { get; set; } = true;
}

public sealed class Plugin : IDalamudPlugin
{
    [PluginService] internal static IDalamudPluginInterface PI { get; private set; } = null!;
    [PluginService] internal static ICommandManager Commands { get; private set; } = null!;
    [PluginService] internal static IFramework Framework { get; private set; } = null!;
    [PluginService] internal static IDataManager Data { get; private set; } = null!;
    [PluginService] internal static IClientState Client { get; private set; } = null!;
    [PluginService] internal static IObjectTable Objects { get; private set; } = null!;
    [PluginService] internal static ICondition Conditions { get; private set; } = null!;
    [PluginService] internal static IGameGui Gui { get; private set; } = null!;
    [PluginService] internal static IPluginLog Log { get; private set; } = null!;
    [PluginService] internal static IChatGui Chat { get; private set; } = null!;

    private readonly WindowSystem windows = new("GearMender");
    private readonly RepairEngine engine;
    private readonly RepairWindow window;
    public Plugin()
    {
        var config = PI.GetPluginConfig() as Settings ?? new Settings();
        config.Threshold = Math.Clamp(config.Threshold, 5, 90);
        config.MaxTeleportGil = Math.Clamp(config.MaxTeleportGil, 0, 10000);
        config.MaxRepairGil = Math.Clamp(config.MaxRepairGil, 0, 100000);
        engine = new(config);
        window = new(engine, config);
        windows.AddWindow(window);
        Commands.AddHandler("/gearmender", new CommandInfo((_, args) => {
            if (args.Trim().Equals("now", StringComparison.OrdinalIgnoreCase)) engine.Request();
            else if (args.Trim().Equals("stop", StringComparison.OrdinalIgnoreCase)) engine.RequestCancel();
            else window.Toggle();
        }) { HelpMessage = "Open GearMender. /gearmender now repairs; /gearmender stop cancels." });
        PI.UiBuilder.Draw += windows.Draw;
        PI.UiBuilder.OpenMainUi += Toggle;
        PI.UiBuilder.OpenConfigUi += Toggle;
        Framework.Update += engine.Tick;
    }
    private void Toggle() => window.Toggle();
    public void Dispose()
    {
        Framework.Update -= engine.Tick;
        engine.Dispose();
        Commands.RemoveHandler("/gearmender");
        PI.UiBuilder.Draw -= windows.Draw;
        PI.UiBuilder.OpenMainUi -= Toggle;
        PI.UiBuilder.OpenConfigUi -= Toggle;
        windows.RemoveAllWindows();
    }
}

internal sealed class RepairWindow : Window
{
    private readonly RepairEngine engine;
    private readonly Settings config;
    public RepairWindow(RepairEngine engine, Settings config) : base("GearMender###GearMender")
    {
        this.engine = engine; this.config = config;
        SizeConstraints = new WindowSizeConstraints { MinimumSize = new Vector2(390, 335), MaximumSize = new Vector2(950, 900) };
        Size = new Vector2(480, 405); SizeCondition = ImGuiCond.FirstUseEver;
    }
    public override void Draw()
    {
        ImGui.TextUnformatted("Equipped gear condition");
        var minimum = engine.Minimum;
        ImGui.ProgressBar(minimum is null ? 0f : Math.Clamp(minimum.Value / 100f, 0f, 1f),
            new Vector2(-1, 26), minimum is null ? "Not available" : $"{minimum:0.0}%  (lowest item)");
        ImGui.Spacing();
        ImGui.BeginDisabled(engine.Busy);
        if (ImGui.Button("Repair Now", new Vector2(-1, 40))) engine.Request();
        ImGui.EndDisabled();
        if (engine.Busy && ImGui.Button("Cancel repair trip", new Vector2(-1, 28))) engine.RequestCancel();
        ImGui.TextWrapped(engine.Status);
        if (!string.IsNullOrEmpty(engine.Destination)) ImGui.TextWrapped($"Destination: {engine.Destination}");
        ImGui.TextDisabled(engine.NavStatus);
        ImGui.Separator();
        var changed = false;
        var auto = config.AutoRepair;
        if (ImGui.Checkbox("Automatically repair when gear is low", ref auto)) { config.AutoRepair = auto; changed = true; }
        var threshold = config.Threshold;
        if (ImGui.SliderInt("Durability threshold", ref threshold, 5, 90, "%d%%")) { config.Threshold = threshold; changed = true; }
        var tp = config.AllowTeleport;
        if (ImGui.Checkbox("Allow teleporting to a mender", ref tp)) { config.AllowTeleport = tp; changed = true; }
        var tg = config.MaxTeleportGil;
        if (ImGui.InputInt("Max teleport gil", ref tg, 100)) { config.MaxTeleportGil = Math.Clamp(tg, 0, 10000); changed = true; }
        var rg = config.MaxRepairGil;
        if (ImGui.InputInt("Max repair gil", ref rg, 1000)) { config.MaxRepairGil = Math.Clamp(rg, 0, 100000); changed = true; }
        if (changed) Plugin.PI.SavePluginConfig(config);
        ImGui.Separator();
        ImGui.TextWrapped("Uses the nearest supported mender, preferring short local walks. vnavmesh is required for walking. Automatic mode is off by default. English game client required for menu confirmation.");
    }
}
