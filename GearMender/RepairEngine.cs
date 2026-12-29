using System.Numerics;
using System.Threading;
using Dalamud.Game;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;

namespace GearMender;

internal sealed unsafe class RepairEngine : IDisposable
{
    private enum Phase { Idle, Teleport, Travel, Open, Ready, Confirm, Verify }
    private readonly Settings config;
    private readonly Navigation nav = new();
    private RepairCatalog? catalog;
    private RepairRoute? route;
    private Phase phase;
    private DateTime deadline, nextTick, notBefore, autoAfter;
    private int requested, cancelled, walkAttempts;
    private uint startTerritory;
    private Vector3 startPosition;
    private bool sawLoading, ownsWalk, ticketConfirmed;
    private nint repairWindow;
    private int expectedCost;
    public float? Minimum { get; private set; }
    public string Status { get; private set; } = "Ready. Click Repair Now to repair equipped items.";
    public string Destination { get; private set; } = "";
    public string NavStatus => nav.Available ? "vnavmesh detected" : "vnavmesh missing — only menders in interaction range can be used";
    public bool Busy => phase != Phase.Idle;
    public RepairEngine(Settings config) => this.config = config;
    public void Request() { if (!Busy) Interlocked.Exchange(ref requested, 1); }
    public void RequestCancel() => Interlocked.Exchange(ref cancelled, 1);
    public void Dispose() { if (ownsWalk) nav.Stop(); }

    private static bool Flag(ConditionFlag f) => Plugin.Conditions[f];
    private static bool Loading => Flag(ConditionFlag.BetweenAreas) || Flag(ConditionFlag.BetweenAreas51);
    private static bool Unsafe => !Plugin.Client.IsLoggedIn || Plugin.Client.IsPvP || Plugin.Client.IsGPosing ||
        Flag(ConditionFlag.InCombat) || Flag(ConditionFlag.BoundByDuty) || Flag(ConditionFlag.BoundByDuty56) || Flag(ConditionFlag.BoundByDuty95) ||
        Flag(ConditionFlag.InDutyQueue) || Flag(ConditionFlag.WaitingForDuty) || Flag(ConditionFlag.WaitingForDutyFinder) ||
        Flag(ConditionFlag.Crafting) || Flag(ConditionFlag.PreparingToCraft) || Flag(ConditionFlag.Gathering) ||
        Flag(ConditionFlag.Fishing) || Flag(ConditionFlag.Unconscious) || Flag(ConditionFlag.WatchingCutscene) ||
        Flag(ConditionFlag.WatchingCutscene78) || Flag(ConditionFlag.OccupiedInCutSceneEvent) ||
        Flag(ConditionFlag.Mounted) || Flag(ConditionFlag.RidingPillion) || Flag(ConditionFlag.InFlight) ||
        Flag(ConditionFlag.Swimming) || Flag(ConditionFlag.Diving) || Flag(ConditionFlag.TradeOpen) ||
        Flag(ConditionFlag.MeldingMateria) || Flag(ConditionFlag.OccupiedSummoningBell) || Flag(ConditionFlag.LoggingOut);
    private static bool IdleEnough => !Unsafe && !Loading && !Flag(ConditionFlag.Casting) &&
        !Flag(ConditionFlag.Occupied) && !Flag(ConditionFlag.OccupiedInEvent) && !Flag(ConditionFlag.OccupiedInQuestEvent) &&
        !Flag(ConditionFlag.Occupied30) && !Flag(ConditionFlag.Occupied33) && !Flag(ConditionFlag.Occupied38) &&
        !Visible("Repair") && !Visible("SelectYesno") && !Visible("SelectString") && !Visible("SelectIconString");
    private static AtkUnitBase* Addon(string name) => Plugin.Gui.GetAddonByName<AtkUnitBase>(name, 1);
    private static bool Visible(string name) { var ptr = Addon(name); return ptr != null && ptr->IsVisible; }
    private static float? Durability()
    {
        var manager = InventoryManager.Instance();
        if (manager == null) return null;
        var bag = manager->GetInventoryContainer(InventoryType.EquippedItems);
        if (bag == null || !bag->IsLoaded || bag->Size <= 0 || bag->Size > 40) return null;
        float? min = null;
        // Equipped items with a repair job are durability-bearing; skip soul crystals, empty slots and items without repair.
        var items = Plugin.Data.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        for (var i = 0; i < bag->Size; i++)
        {
            var item = bag->GetInventorySlot(i);
            if (item == null || item->ItemId == 0 || !items.TryGetRow(item->GetBaseItemId(), out var data) || data.ClassJobRepair.RowId == 0) continue;
            var percent = item->GetCondition() / 300f;
            min = min is null ? percent : Math.Min(min.Value, percent);
        }
        return min;
    }
    public void Tick(IFramework framework)
    {
        if (Interlocked.Exchange(ref cancelled, 0) == 1)
        {
            End("Cancelled. Any already-spent teleport fee cannot be refunded.", true);
            Interlocked.Exchange(ref requested, 0);
            return;
        }
        var now = DateTime.UtcNow;
        if (now < nextTick) return;
        nextTick = now.AddMilliseconds(300);
        try
        {
            var player = Plugin.Objects.LocalPlayer;
            if (Plugin.Client.IsLoggedIn && !Loading && player != null) Minimum = Durability();
            else Minimum = null;
            if (!Busy)
            {
                if (Interlocked.Exchange(ref requested, 0) == 1) Start();
                else if (config.AutoRepair && now >= autoAfter && Minimum is float min && min <= config.Threshold && IdleEnough) Start();
                return;
            }
            // During our teleport, the local player can temporarily disappear.
            if (now > deadline) { End("Timed out: " + phase + ". Try again when safe.", true); return; }
            if (phase == Phase.Teleport && (Loading || player == null)) { sawLoading = true; return; }
            if (Unsafe || player == null || (Loading && phase != Phase.Teleport)) { End("Stopped: character is busy or in an unsafe state.", true); return; }
            if (now < notBefore) return;
            switch (phase)
            {
                case Phase.Teleport: CheckTeleport(player.Position); break;
                case Phase.Travel: Travel(player.Position); break;
                case Phase.Open: OpenRepair(); break;
                case Phase.Ready: Repair(); break;
                case Phase.Confirm: Confirm(); break;
                case Phase.Verify: Verify(); break;
            }
        }
        catch (Exception e)
        {
            Plugin.Log.Error(e, "GearMender repair trip failed");
            End("Repair stopped: " + e.Message, true);
        }
    }
    private void Start()
    {
        autoAfter = DateTime.UtcNow.AddMinutes(2);
        if (Plugin.Client.ClientLanguage != ClientLanguage.English) { Status = "English game client required."; return; }
        if (!IdleEnough || Plugin.Objects.LocalPlayer is not {} player) { Status = "Busy — finish your duty, combat, dialogue or other activity and dismount first."; return; }
        if (Minimum is null) { Status = "Equipped gear condition unavailable."; return; }
        if (Minimum.Value >= 100f) { Status = "All equipped repairable gear is already at 100% or higher."; return; }
        if (nav.Active) { Status = "vnavmesh is already moving; stop that route first."; return; }
        catalog ??= new RepairCatalog();
        var manager = InventoryManager.Instance();
        if (manager == null) { Status = "Inventory not available."; return; }
        route = catalog.Choose(player.Position, Plugin.Client.TerritoryType, Plugin.Client.MapId, nav.Available, config.AllowTeleport, config.MaxTeleportGil, manager->GetGil());
        if (route is null) { Status = $"No supported reachable mender ({catalog.LocationCount} catalog entries). Unlock a nearby aetheryte, install vnavmesh, or stand near a mender."; return; }
        Destination = route.Name + (route.Aetheryte != 0 ? $" ({route.Gil:N0} gil teleport)" : "");
        walkAttempts = 0; ownsWalk = false; repairWindow = 0; expectedCost = 0;
        startTerritory = Plugin.Client.TerritoryType; startPosition = player.Position; sawLoading = false; ticketConfirmed = false;
        if (route.Aetheryte != 0)
        {
            var teleport = Telepo.Instance();
            if (teleport == null || !teleport->Teleport(route.Aetheryte, route.SubIndex)) { End("Teleport request failed.", true); return; }
            Set(Phase.Teleport, 65, "Teleporting to " + route.Name, 1000);
        }
        else Set(Phase.Travel, 90, "Walking to nearby mender.", 0);
    }
    private void CheckTeleport(Vector3 from)
    {
        if (route is null) return;
        if (Visible("SelectYesno"))
        {
            var dialog = Plugin.Gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
            var prompt = dialog != null && dialog->PromptText != null ? dialog->PromptText->NodeText.ToString() : "";
            if (!ticketConfirmed && dialog != null && dialog->IsReady && dialog->YesButton != null && dialog->YesButton->IsEnabled &&
                prompt.Contains("aetheryte ticket", StringComparison.OrdinalIgnoreCase) &&
                (prompt.Contains("use", StringComparison.OrdinalIgnoreCase) || prompt.Contains("expend", StringComparison.OrdinalIgnoreCase)))
            {
                ticketConfirmed = true;
                dialog->FireCallbackInt(0);
                Status = "Using an aetheryte ticket for this repair trip.";
                notBefore = DateTime.UtcNow.AddSeconds(1);
            }
            else if (!ticketConfirmed) End("Unexpected teleport confirmation. Please handle it manually.", true);
            return;
        }
        if (Loading || Flag(ConditionFlag.Casting)) return;
        if (Plugin.Client.TerritoryType != route.Mender.Territory) return;
        if (sawLoading || Plugin.Client.TerritoryType != startTerritory || Vector3.Distance(from, startPosition) > 20)
            Set(Phase.Travel, 120, "Arrived. Navigating to repair NPC.", 1500);
    }
    private void Travel(Vector3 from)
    {
        if (route is null || catalog is null) { End("No route.", true); return; }
        if (Loading || Plugin.Client.TerritoryType != route.Mender.Territory) { End("Unexpected zone change.", true); return; }
        if (Visible("SelectYesno") || Visible("SelectString") || Visible("SelectIconString") || Visible("Repair") ||
            Flag(ConditionFlag.OccupiedInEvent) || Flag(ConditionFlag.OccupiedInQuestEvent))
        { End("Unexpected dialogue. Cancelled to avoid interfering.", true); return; }
        var npc = catalog.FindLive(route.Mender);
        var goal = npc?.Position ?? route.Mender.Position;
        if (npc != null && Vector3.Distance(from, npc.Position) <= 3.1f)
        {
            if (ownsWalk) { nav.Stop(); ownsWalk = false; }
            var ts = TargetSystem.Instance();
            if (ts == null) { End("Target system unavailable.", true); return; }
            var native = (FFXIVClientStructs.FFXIV.Client.Game.Object.GameObject*)npc.Address;
            if (native == null || !npc.IsTargetable) return;
            ts->InteractWithObject(native, false);
            Set(Phase.Open, 20, "Opening mender's repair menu.", 700);
            return;
        }
        if (!nav.Available) { End("vnavmesh required for the walk. Move closer to the mender and try again.", true); return; }
        if (!nav.Ready) { Status = "Waiting for vnavmesh to build the zone mesh."; return; }
        if (Flag(ConditionFlag.Casting)) { End("Interrupted by another action.", true); return; }
        if (nav.Active) { if (!ownsWalk) End("Another plugin started moving the character.", true); return; }
        if (walkAttempts >= 3) { End("The mender could not be reached.", true); return; }
        if (npc == null && route.Mender.Approximate)
        {
            // The map marker is horizontal. Ask the active zone's mesh to resolve elevation.
            var floor = nav.Floor(new(goal.X,from.Y + 25,goal.Z)) ?? nav.Floor(new(goal.X,from.Y + 100,goal.Z));
            if (floor is null) { End("Could not resolve a walkable floor at the repair marker.", true); return; }
            goal = floor.Value;
        }
        if (npc == null && Vector3.Distance(from, goal) < 5f) { End("Expected mender not present at recorded location.", true); return; }
        walkAttempts++;
        if (nav.Walk(goal)) { ownsWalk = true; notBefore = DateTime.UtcNow.AddSeconds(2); Status = "Walking to repair NPC."; }
        else notBefore = DateTime.UtcNow.AddSeconds(2);
    }
    private void OpenRepair()
    {
        if (Visible("Repair"))
        {
            var a = Plugin.Gui.GetAddonByName<AddonRepair>("Repair", 1);
            if (a == null || !a->IsReady) return;
            var agent = AgentRepair.Instance();
            if (agent == null || agent->UseSelfRepair || agent->IsSelfRepairOpen || agent->NpcRepairCallback == null)
            { End("Not an NPC repair window.", true); return; }
            repairWindow = (nint)a;
            Set(Phase.Ready, 15, "Checking the repair price.", 600);
            return;
        }
        if (Visible("SelectYesno")) { End("Unexpected confirmation before repair.", true); return; }
        if (Visible("SelectString"))
        {
            var a = Plugin.Gui.GetAddonByName<AddonSelectString>("SelectString", 1);
            if (a != null && a->IsReady) SelectRepair(&a->PopupMenu.PopupMenu, &a->AtkUnitBase);
        }
        else if (Visible("SelectIconString"))
        {
            var a = Plugin.Gui.GetAddonByName<AddonSelectIconString>("SelectIconString", 1);
            if (a != null && a->IsReady) SelectRepair(&a->PopupMenu.PopupMenu, &a->AtkUnitBase);
        }
    }
    private void SelectRepair(PopupMenu* menu, AtkUnitBase* addon)
    {
        if (menu == null || menu->EntryNames == null || menu->EntryCount <= 0 || menu->EntryCount > 32) return;
        for (var i = 0; i < menu->EntryCount; i++)
        {
            var entry = menu->EntryNames[i].ToString().Trim();
            if (!entry.Equals("Repair", StringComparison.OrdinalIgnoreCase) &&
                !entry.Equals("Repair gear", StringComparison.OrdinalIgnoreCase) &&
                !entry.Equals("Repair equipment", StringComparison.OrdinalIgnoreCase)) continue;
            addon->FireCallbackInt(i);
            notBefore = DateTime.UtcNow.AddSeconds(1);
            return;
        }
        End("Mender menu does not contain a recognized Repair option.", true);
    }
    private void Repair()
    {
        var a = Plugin.Gui.GetAddonByName<AddonRepair>("Repair", 1);
        var agent = AgentRepair.Instance();
        if (a == null || (nint)a != repairWindow || !a->IsVisible) { End("Repair window closed.", true); return; }
        if (agent == null || agent->UseSelfRepair || agent->IsSelfRepairOpen || agent->NpcRepairCallback == null) { End("Not an NPC repair window.", true); return; }
        if (agent->Filter != AgentRepair.ItemFilter.Equipped)
        {
            agent->Filter = AgentRepair.ItemFilter.Equipped;
            agent->ChangeRepairInventory(false);
            notBefore = DateTime.UtcNow.AddSeconds(1);
            return;
        }
        if (!a->IsReady || agent->IsAddonRefreshPending || agent->ProcessedFilterItemCount < agent->FilterItemCount) return;
        if (Minimum >= 100f) { Complete(); return; }
        if (Visible("SelectYesno")) { End("Unexpected confirmation.", true); return; }
        if (a->RepairAllButton == null || !a->RepairAllButton->IsEnabled || agent->ShownRepairEntryAmount <= 0) return;
        var cost = agent->TotalRepairCost;
        var inventory = InventoryManager.Instance();
        if (inventory == null || cost <= 0 || cost > config.MaxRepairGil || cost > inventory->GetGil())
        { End($"Repair price {cost:N0} gil is invalid or exceeds your budget.", true); return; }
        expectedCost = cost;
        a->FireCallbackInt(0);
        Set(Phase.Confirm, 15, $"Repair all requested ({cost:N0} gil).", 400);
    }
    private void Confirm()
    {
        if (Minimum >= 100f) { Complete(); return; }
        var a = Plugin.Gui.GetAddonByName<AddonSelectYesno>("SelectYesno", 1);
        if (a == null || !a->IsVisible || !a->IsReady) return;
        var repair = Plugin.Gui.GetAddonByName<AddonRepair>("Repair", 1);
        var agent = AgentRepair.Instance();
        if (repair == null || (nint)repair != repairWindow || agent == null || agent->UseSelfRepair ||
            agent->TotalRepairCost != expectedCost || expectedCost > config.MaxRepairGil)
        { End("Repair context changed before confirmation.", true); return; }
        var prompt = a->PromptText == null ? "" : a->PromptText->NodeText.ToString();
        if (!prompt.Contains("repair", StringComparison.OrdinalIgnoreCase) || a->YesButton == null || !a->YesButton->IsEnabled ||
            (agent->DialogAddonId > 0 && agent->DialogAddonId != a->Id))
        { End("Unrecognized repair confirmation; no gil spent by confirmation.", true); return; }
        a->FireCallbackInt(0);
        Set(Phase.Verify, 20, "Repair confirmed. Verifying gear condition.", 700);
    }
    private void Verify()
    {
        if (Minimum >= 100f) Complete();
    }
    private void Complete()
    {
        var a = Plugin.Gui.GetAddonByName<AddonRepair>("Repair", 1);
        if (a != null && (nint)a == repairWindow && a->IsVisible && !Visible("SelectYesno")) a->Close(true);
        End("Repair complete! Equipped gear is at least 100%.", false);
    }
    private void Set(Phase state, int seconds, string status, int delayMs)
    {
        phase = state; Status = status;
        deadline = DateTime.UtcNow.AddSeconds(seconds);
        notBefore = DateTime.UtcNow.AddMilliseconds(delayMs);
    }
    private void End(string message, bool failed)
    {
        if (ownsWalk) { nav.Stop(); ownsWalk = false; }
        phase = Phase.Idle; route = null; repairWindow = 0; Status = message;
        autoAfter = DateTime.UtcNow.AddMinutes(failed ? 5 : 2);
        Plugin.Chat.Print("[GearMender] " + message);
    }
}
