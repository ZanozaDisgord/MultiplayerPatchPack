using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Runtime.CompilerServices;
using HarmonyLib;
using RimWorld;
using RimworldMultiplayer.Api;
using UnityEngine;
using Verse;
using Verse.AI;
using Verse.Sound;

namespace IsekaiDungeonsMultiplayer;

/// <summary>
/// Each player spins their own treasure chest individually with the full
/// animated Window_TreasureReel (non-pausing). The host rolls and holds the
/// prize, routes the ceremony to the player whose pawn opened the chest, and
/// drops the prize when that player claims or closes the reel.
/// </summary>
internal static class Treasure
{
    internal const string CeremonyChannel = "isekai.chest10";
    internal const string ClaimChannel = "isekai.chest10.claim";
    internal const string OpenChannel = "isekai.chest10.open";
    internal const string NoticeChannel = "isekai.chest10.notice";

    const int StripLength = 48;
    const int WinnerIndex = 42;

    sealed class Pending
    {
        public Thing Chest = null!;
        public Pawn? Opener;
        public Thing Prize = null!;
        public int Slot;
        public int Colony;
        public string Payload = "";
    }

    sealed class ReelMeta
    {
        public readonly int ChestId;
        public readonly string PrizeLabel;

        public ReelMeta(int chestId, string prizeLabel)
        {
            ChestId = chestId;
            PrizeLabel = prizeLabel;
        }
    }

    static readonly Dictionary<int, Pending> pending = new();
    static readonly Dictionary<int, int> lastOrderer = new();
    static readonly ConditionalWeakTable<Window, ReelMeta> activeReels = new();

    static Type? chestType;
    static Type? reelType;
    static FieldInfo? reelAwardedField;
    static FieldInfo? reelTierField;
    static FieldInfo? reelStripField;

    internal static void Register()
    {
        Multiplayer.RegisterPlayerHandler(CeremonyChannel, ShowCeremony);
        Multiplayer.RegisterPlayerHandler(NoticeChannel, ShowNotice);
        var claimStatus = Multiplayer.RegisterInputChannel(ClaimChannel, ReceiveClaim);
        var openStatus = Multiplayer.RegisterInputChannel(OpenChannel, ReceiveOpenOrder);
        Log.Message(Bind.Log + $"Treasure v10 channels: claim={claimStatus}, open={openStatus}");
    }

    internal static void Install(Harmony harmony)
    {
        chestType = Bind.Type("IsekaiDungeons.TreasureChest");
        reelType = Bind.Type("IsekaiDungeons.Window_TreasureReel");

        var begin = Bind.Method("IsekaiDungeons.TreasureChest", "BeginOpening", typeof(Pawn));
        if (begin == null) Bind.WarnMissing("TreasureChest.BeginOpening");
        else harmony.Patch(begin, prefix: new HarmonyMethod(typeof(Treasure), nameof(BeginOpeningPrefix)));

        var award = Bind.Method("IsekaiDungeons.TreasureChest", "Award", typeof(Thing));
        if (award == null) Bind.WarnMissing("TreasureChest.Award");
        else harmony.Patch(award, prefix: new HarmonyMethod(typeof(Treasure), nameof(AwardPrefix)));

        var menu = chestType?.GetMethod("GetFloatMenuOptions",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly,
            null, new[] { typeof(Pawn) }, null);
        if (menu != null)
            harmony.Patch(menu, postfix: new HarmonyMethod(typeof(Treasure), nameof(ChestMenuPostfix)));

        // Auto-award any spinning chests on a floor right before Retire destroys it.
        var retire = Bind.Method("IsekaiDungeons.TowerFloors", "Retire", typeof(Map), typeof(Map));
        if (retire != null)
            harmony.Patch(retire, prefix: new HarmonyMethod(typeof(Treasure), nameof(FlushFloorPrefix)) { priority = Priority.First });

        if (reelType != null)
        {
            reelAwardedField = AccessTools.Field(reelType, "awarded");
            reelTierField = AccessTools.Field(reelType, "tier");
            reelStripField = AccessTools.Field(reelType, "strip");

            var doAward = AccessTools.Method(reelType, "DoAward");
            if (doAward != null)
                harmony.Patch(doAward, prefix: new HarmonyMethod(typeof(Treasure), nameof(ReelDoAwardPrefix)));

            var getPrize = AccessTools.PropertyGetter(reelType, "Prize");
            if (getPrize != null)
                harmony.Patch(getPrize, prefix: new HarmonyMethod(typeof(Treasure), nameof(ReelPrizePrefix)));

            try
            {
                var drawResult = AccessTools.Method(reelType, "DrawResult", new[] { typeof(Rect) });
                if (drawResult != null)
                    harmony.Patch(drawResult, transpiler: new HarmonyMethod(typeof(Treasure), nameof(ReelDrawResultTranspiler)));
            }
            catch (Exception exception)
            {
                Log.Warning(Bind.Log + "Treasure reel label transpiler skipped: " + exception.Message);
            }
        }
    }

    static void ShowNotice(string text) =>
        Messages.Message("Сундук · " + text, MessageTypeDefOf.NeutralEvent, false);

    static void Notify(int slot, string text)
    {
        if (slot == Multiplayer.LocalPlayer) ShowNotice(text);
        else Multiplayer.SendToPlayer(slot, NoticeChannel, text);
    }

    static IEnumerable<FloatMenuOption> ChestMenuPostfix(IEnumerable<FloatMenuOption> options,
        Thing __instance, Pawn selPawn)
    {
        bool inMp = Multiplayer.InSession;
        bool guest = inMp && !Multiplayer.IsHost;
        foreach (var opt in options)
        {
            if (opt == null) continue;
            if (inMp && !opt.Disabled && opt.action != null && __instance != null && selPawn != null)
            {
                var chest = __instance;
                var pawn = selPawn;
                if (guest)
                {
                    if (TowerMove.OwnsPawn(pawn, Multiplayer.LocalPlayer) && chest.Map != null)
                    {
                        opt.action = new LocalTrigger("chest:" + chest.thingIDNumber, () =>
                            RequestOpenChest(chest, pawn)).Invoke;
                    }
                }
                else
                {
                    var original = opt.action;
                    opt.action = () =>
                    {
                        lastOrderer[chest.thingIDNumber] = Multiplayer.CurrentPlayer;
                        original();
                    };
                }
            }
            yield return opt;
        }
    }

    static void RequestOpenChest(Thing chest, Pawn pawn)
    {
        if (chest.Map == null) return;
        string payload = $"{chest.Map.uniqueID}|{chest.thingIDNumber}|{pawn.thingIDNumber}";
        if (!Multiplayer.SendInput(OpenChannel, payload))
            ShowNotice("Не удалось отправить приказ открыть сундук.");
        else
            Log.Message(Bind.Log + $"Treasure v10 open sent slot={Multiplayer.LocalPlayer} chest={chest.thingIDNumber} pawn={pawn.thingIDNumber}");
    }

    static void ReceiveOpenOrder(int slot, string payload)
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost || string.IsNullOrEmpty(payload)) return;
        var parts = payload.Split('|');
        if (parts.Length != 3
            || !int.TryParse(parts[0], out int mapId)
            || !int.TryParse(parts[1], out int chestId)
            || !int.TryParse(parts[2], out int pawnId))
            return;

        try
        {
            Map? map = Find.Maps.FirstOrDefault(m => m.uniqueID == mapId);
            Thing? chest = map?.listerThings.AllThings.FirstOrDefault(t => t.thingIDNumber == chestId);
            if (chest == null)
            {
                chest = Find.Maps.SelectMany(m => m.listerThings.AllThings)
                    .FirstOrDefault(t => t.thingIDNumber == chestId);
                map = chest?.Map;
            }
            Pawn? pawn = map?.mapPawns.AllPawnsSpawned.FirstOrDefault(p => p.thingIDNumber == pawnId);
            if (map == null || chest == null || !chest.Spawned || chest.Destroyed
                || chestType?.IsInstanceOfType(chest) != true)
            {
                Notify(slot, "Сундук уже исчез.");
                return;
            }
            if (pawn == null || !pawn.Spawned || pawn.Map != map || !TowerMove.OwnsPawn(pawn, slot))
            {
                Notify(slot, "Хост не нашёл пешку твоей колонии на карте.");
                return;
            }

            var jobDef = DefDatabase<JobDef>.GetNamedSilentFail("IsekaiDungeons_OpenTreasureChest");
            if (jobDef == null)
            {
                Notify(slot, "Задание открытия сундука не найдено.");
                return;
            }

            using (TowerMove.EnterFloor(map))
            using (Multiplayer.ColonyScope(pawn.Faction))
            {
                TowerMove.PrepareFloor(map, pawn);
                if (chest.IsForbidden(pawn.Faction))
                    chest.SetForbidden(false, warnOnFail: false);

                lastOrderer[chest.thingIDNumber] = slot;
                var job = JobMaker.MakeJob(jobDef, chest);
                job.playerForced = true;
                if (!pawn.jobs.TryTakeOrderedJob(job, JobTag.Misc))
                    Notify(slot, "Пешка не смогла взять задание открыть сундук.");
                else
                    Log.Message(Bind.Log + $"Treasure v10 open accepted slot={slot} chest={chestId} pawn={pawnId}");
            }
        }
        catch (Exception exception)
        {
            Log.Error(Bind.Log + "Treasure v10 open order failed: " + exception);
            Notify(slot, "Ошибка хоста при открытии сундука.");
        }
    }

    static int ResolveOpenerSlot(Thing chest, Pawn? opener)
    {
        int colony = opener != null ? Multiplayer.ThingColony(opener) : -1;

        if (lastOrderer.TryGetValue(chest.thingIDNumber, out int orderedSlot))
        {
            var orderedPlayer = Multiplayer.Player(orderedSlot);
            if (orderedPlayer != null && orderedPlayer.Connected && !orderedPlayer.IsSpectator
                && (colony <= 0 || orderedPlayer.Colony == colony))
                return orderedSlot;
        }

        if (colony > 0)
        {
            var colonyPlayer = Multiplayer.Players.FirstOrDefault(p =>
                p.Connected && !p.IsSpectator && p.Colony == colony);
            if (colonyPlayer != null)
                return colonyPlayer.Slot;
        }

        int current = Multiplayer.CurrentPlayer;
        var currentPlayer = Multiplayer.Player(current);
        if (currentPlayer != null && currentPlayer.Connected && !currentPlayer.IsSpectator)
            return current;

        return Multiplayer.LocalPlayer;
    }

    internal static bool BeginOpeningPrefix(object __instance, Pawn opener)
    {
        if (!Multiplayer.InSession) return true;
        if (!Multiplayer.IsHost) return false;
        if (__instance is not Thing chest || chest.Destroyed) return false;

        int slot = ResolveOpenerSlot(chest, opener);
        int colony = opener != null ? Multiplayer.ThingColony(opener) : -1;

        // If already rolled and waiting to be claimed, re-show to its owner instead of double-rolling.
        if (pending.TryGetValue(chest.thingIDNumber, out var existing))
        {
            if (slot == existing.Slot || (colony > 0 && colony == existing.Colony))
                SendCeremony(slot, existing.Payload);
            return false;
        }

        MarkOpened(chest);
        Thing? prize;
        string payload;
        using (Multiplayer.ProductionScope(opener ?? (object)chest))
            prize = Roll(chest, out payload);
        if (prize == null)
        {
            Log.Warning(Bind.Log + "Host could not roll a treasure chest; leaving the chest for another try.");
            return false;
        }

        pending[chest.thingIDNumber] = new Pending
        {
            Chest = chest,
            Opener = opener,
            Prize = prize,
            Slot = slot,
            Colony = colony,
            Payload = payload,
        };
        lastOrderer.Remove(chest.thingIDNumber);

        Log.Message(Bind.Log + $"Treasure v10 rolled chest={chest.thingIDNumber} opener={opener?.LabelShort ?? "?"} slot={slot} prize={prize.LabelCap}");
        SendCeremony(slot, payload);
        return false;
    }

    static void SendCeremony(int slot, string payload)
    {
        if (slot == Multiplayer.LocalPlayer) ShowCeremony(payload);
        else Multiplayer.SendToPlayer(slot, CeremonyChannel, payload);
    }

    internal static bool AwardPrefix()
    {
        // Clients never place the prize. The host places it from Claim.
        return !Multiplayer.InSession || Multiplayer.IsHost;
    }

    static void FlushFloorPrefix(Map? __0)
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost || __0 == null || pending.Count == 0)
            return;

        foreach (var item in pending.Values.ToArray())
        {
            if (item.Chest.MapHeld == __0)
                Award(item);
        }
    }

    static void ReceiveClaim(int slot, string payload)
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost) return;
        if (!int.TryParse(payload, NumberStyles.Integer, CultureInfo.InvariantCulture, out int chestId))
            return;
        ClaimForSlot(slot, chestId);
    }

    static void ClaimForSlot(int slot, int chestId)
    {
        if (!pending.TryGetValue(chestId, out var item)) return;
        var player = Multiplayer.Player(slot);
        bool allowed = slot == item.Slot
            || (item.Colony > 0 && player != null && !player.IsSpectator && player.Colony == item.Colony)
            || (item.Opener != null && TowerMove.OwnsPawn(item.Opener, slot));
        if (!allowed)
        {
            Log.Warning(Bind.Log + $"Treasure v10 refused claim chest={chestId} by slot={slot} (owner slot={item.Slot})");
            return;
        }
        Award(item);
    }

    internal static void TickHost()
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost || pending.Count == 0) return;
        foreach (var item in pending.Values.ToArray())
        {
            if (item.Chest.Destroyed)
            {
                pending.Remove(item.Chest.thingIDNumber);
                if (item.Prize != null && !item.Prize.Destroyed)
                    item.Prize.Destroy();
                continue;
            }
            var player = Multiplayer.Player(item.Slot);
            if (player == null || !player.Connected) Award(item);
        }
    }

    static void Award(Pending item)
    {
        pending.Remove(item.Chest.thingIDNumber);
        if (item.Chest.Destroyed || item.Prize == null || item.Prize.Destroyed) return;
        var award = AccessTools.Method(item.Chest.GetType(), "Award", new[] { typeof(Thing) });
        if (award == null)
        {
            Log.Error(Bind.Log + "TreasureChest.Award is missing; prize was not placed.");
            return;
        }

        Map? map = item.Chest.MapHeld;
        Faction? faction = item.Opener?.Faction is { IsPlayer: true } f ? f : null;
        object producer = item.Opener ?? (object)item.Chest;

        using (TowerMove.EnterFloor(map))
        using (faction != null ? Multiplayer.ColonyScope(faction) : null)
        using (Multiplayer.ProductionScope(producer))
            award.Invoke(item.Chest, new object[] { item.Prize });
    }

    static void MarkOpened(Thing chest)
    {
        Bind.Set(chest, "opened", true);
        if (chest.Spawned && chest.Map != null)
        {
            chest.Map.mapDrawer.MapMeshDirty(chest.Position, MapMeshFlagDefOf.Things);
            try { SoundDefOf.CryptosleepCasket_Eject.PlayOneShot(new TargetInfo(chest.Position, chest.Map)); }
            catch { /* audio optional */ }
        }
    }

    static Thing? Roll(Thing chest, out string payload)
    {
        payload = "";
        int tier = 1;
        var tierProp = AccessTools.Property(chest.GetType(), "Tier");
        if (tierProp?.GetValue(chest) is int t) tier = t;

        var pool = Bind.Type("IsekaiDungeons.TreasurePool");
        var roll = pool == null ? null : AccessTools.Method(pool, "RollEntry", new[] { typeof(int) });
        var make = pool == null ? null : AccessTools.Method(pool, "MakePrize");
        if (roll == null || make == null) return null;

        var strip = new List<(string Def, int Rarity)>(StripLength);
        object? winner = null;
        for (int i = 0; i < StripLength; i++)
        {
            object entry = roll.Invoke(null, new object[] { tier })!;
            var def = EntryDef(entry);
            int rarity = EntryRarity(entry);
            strip.Add((def?.defName ?? "", rarity));
            if (i == WinnerIndex) winner = entry;
        }
        if (winner == null) return null;
        if (make.Invoke(null, new[] { winner, tier }) is not Thing prize) return null;

        var parts = new List<string>(4 + strip.Count)
        {
            chest.thingIDNumber.ToString(CultureInfo.InvariantCulture),
            tier.ToString(CultureInfo.InvariantCulture),
            prize.LabelCap.ToString().Replace('|', '/'),
            EntryRarity(winner).ToString(CultureInfo.InvariantCulture),
        };
        foreach (var card in strip)
            parts.Add(card.Def + ":" + card.Rarity.ToString(CultureInfo.InvariantCulture));
        payload = string.Join("|", parts);
        if (payload.Length > 16000)
            payload = string.Join("|", parts.Take(4));
        return prize;
    }

    static ThingDef? EntryDef(object entry) =>
        AccessTools.Field(entry.GetType(), "def")?.GetValue(entry) as ThingDef;

    static int EntryRarity(object entry)
    {
        var value = AccessTools.Field(entry.GetType(), "rarity")?.GetValue(entry);
        return value == null ? 0 : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    }

    static void ShowCeremony(string payload)
    {
        if (string.IsNullOrEmpty(payload)) return;
        if (TryOpenNativeReel(payload)) return;
        Find.WindowStack.Add(new Window_HostChest(payload));
    }

    static bool TryOpenNativeReel(string payload)
    {
        if (reelType == null || reelStripField == null || reelTierField == null)
            return false;

        try
        {
            var parts = payload.Split('|');
            if (parts.Length < 4
                || !int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int chestId)
                || !int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int tier))
                return false;

            string prizeLabel = parts[2];
            int winnerRarity = int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out int wr) ? wr : 0;

            var entryType = Bind.Type("IsekaiDungeons.TreasurePool+Entry");
            var rarityType = Bind.Type("IsekaiDungeons.TreasureRarity");
            var defField = entryType == null ? null : AccessTools.Field(entryType, "def");
            var rarityField = entryType == null ? null : AccessTools.Field(entryType, "rarity");
            if (entryType == null || rarityType == null || defField == null || rarityField == null)
                return false;

            if (Activator.CreateInstance(reelType, new object?[] { null, null }) is not Window window)
                return false;

            // Never pause other players when spinning a case in multiplayer.
            window.forcePause = false;
            reelTierField.SetValue(window, Math.Clamp(tier, 1, 4));

            if (reelStripField.GetValue(window) is not IList strip)
                return false;

            var cards = new List<(ThingDef? Def, int Rarity)>(StripLength);
            for (int i = 4; i < parts.Length && cards.Count < StripLength; i++)
            {
                var cardBits = parts[i].Split(':');
                var def = DefDatabase<ThingDef>.GetNamedSilentFail(cardBits[0]);
                int r = cardBits.Length > 1 && int.TryParse(cardBits[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int rv) ? rv : 0;
                cards.Add((def, Math.Clamp(r, 0, 3)));
            }

            if (cards.Count >= StripLength)
            {
                strip.Clear();
                for (int i = 0; i < StripLength; i++)
                {
                    object boxed = Activator.CreateInstance(entryType)!;
                    defField.SetValue(boxed, cards[i].Def);
                    rarityField.SetValue(boxed, Enum.ToObject(rarityType, (byte)cards[i].Rarity));
                    strip.Add(boxed);
                }
            }
            else if (strip.Count > WinnerIndex)
            {
                object winBoxed = strip[WinnerIndex]!;
                rarityField.SetValue(winBoxed, Enum.ToObject(rarityType, (byte)Math.Clamp(winnerRarity, 0, 3)));
                strip[WinnerIndex] = winBoxed;
            }
            else
            {
                return false;
            }

            activeReels.Add(window, new ReelMeta(chestId, prizeLabel));
            Find.WindowStack.Add(window);
            return true;
        }
        catch (Exception exception)
        {
            Log.Warning(Bind.Log + "Native treasure reel fallback: " + exception.Message);
            return false;
        }
    }

    static bool ReelDoAwardPrefix(Window __instance)
    {
        if (!activeReels.TryGetValue(__instance, out var meta))
            return true;

        if (reelAwardedField?.GetValue(__instance) is true)
            return false;

        reelAwardedField?.SetValue(__instance, true);
        RequestClaim(meta.ChestId);
        return false;
    }

    static bool ReelPrizePrefix(Window __instance, ref Thing? __result)
    {
        if (!activeReels.TryGetValue(__instance, out _))
            return true;

        __result = null;
        return false;
    }

    static IEnumerable<CodeInstruction> ReelDrawResultTranspiler(IEnumerable<CodeInstruction> instructions)
    {
        var resolve = AccessTools.Method(typeof(Treasure), nameof(ResolveDisplayLabel));
        bool patched = false;
        foreach (var instruction in instructions)
        {
            yield return instruction;
            if (!patched && instruction.operand is MethodInfo method
                && method.Name == "ToString" && method.ReturnType == typeof(string)
                && method.GetParameters().Length == 0)
            {
                patched = true;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, resolve);
            }
        }
    }

    internal static string ResolveDisplayLabel(string fallback, Window window)
    {
        if (window != null && activeReels.TryGetValue(window, out var meta)
            && !string.IsNullOrEmpty(meta.PrizeLabel))
            return meta.PrizeLabel;
        return fallback;
    }

    internal static void RequestClaim(int chestId)
    {
        if (chestId <= 0) return;
        if (!Multiplayer.InSession || Multiplayer.IsHost)
        {
            ClaimForSlot(Multiplayer.LocalPlayer, chestId);
            return;
        }
        if (!Multiplayer.SendInput(ClaimChannel, chestId.ToString(CultureInfo.InvariantCulture)))
            Log.Warning(Bind.Log + "Could not send treasure chest claim for chest=" + chestId);
    }
}

/// <summary>Fallback ceremony if the native Window_TreasureReel cannot be instantiated.</summary>
internal sealed class Window_HostChest : Window
{
    readonly int chestId;
    readonly string prize;
    readonly int rarity;
    readonly List<string> cards = new();
    readonly float openedAt;
    bool claimed;

    public override Vector2 InitialSize => new(640f, 280f);

    public Window_HostChest(string payload)
    {
        var parts = payload.Split('|');
        chestId = parts.Length > 0 && int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : 0;
        prize = parts.Length > 2 ? parts[2] : "";
        rarity = parts.Length > 3 && int.TryParse(parts[3], NumberStyles.Integer, CultureInfo.InvariantCulture, out var r) ? r : 0;
        for (int i = 4; i < parts.Length; i++) cards.Add(parts[i]);
        openedAt = UnityEngine.Time.realtimeSinceStartup;
        doCloseX = false;
        closeOnCancel = true;
        absorbInputAroundWindow = true;
        forcePause = false;
    }

    public override void DoWindowContents(Rect inRect)
    {
        Text.Font = GameFont.Medium;
        string title = "IsekaiDungeons.Treasure.ChestBronze".CanTranslate()
            ? "IsekaiDungeons.Treasure.ChestBronze".Translate().ToString()
            : "Treasure";
        Widgets.Label(new Rect(0f, 0f, inRect.width, 32f), title);
        Text.Font = GameFont.Small;

        const float spin = 6.4f;
        float t = UnityEngine.Mathf.Clamp01((UnityEngine.Time.realtimeSinceStartup - openedAt) / spin);
        string shown = prize;
        if (t < 1f && cards.Count > 0)
        {
            int index = UnityEngine.Mathf.Clamp((int)(t * (cards.Count - 1)), 0, cards.Count - 1);
            var defName = cards[index].Split(':')[0];
            shown = DefDatabase<ThingDef>.GetNamedSilentFail(defName)?.LabelCap ?? defName;
        }

        Widgets.Label(new Rect(0f, 48f, inRect.width, 28f), shown);
        if (t >= 1f)
            Widgets.Label(new Rect(0f, 84f, inRect.width, 28f), prize + RaritySuffix(rarity));

        string takeLabel = "IsekaiDungeons.Treasure.Take".CanTranslate()
            ? "IsekaiDungeons.Treasure.Take".Translate().ToString()
            : "Take";
        if (t >= 1f && Widgets.ButtonText(new Rect(inRect.width / 2f - 80f, inRect.height - 40f, 160f, 32f), takeLabel))
            Close();
    }

    public override void PostClose()
    {
        base.PostClose();
        if (claimed || chestId == 0) return;
        claimed = true;
        Treasure.RequestClaim(chestId);
    }

    static string RaritySuffix(int rarity) => rarity switch
    {
        1 => "  (Rare)",
        2 => "  (Epic)",
        3 => "  (Legendary)",
        _ => "",
    };
}
