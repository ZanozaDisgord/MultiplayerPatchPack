using System.Collections;
using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerQuests;

internal static class GuildBoard
{
    const string BoardChannel = "rmq.board";
    const string AcceptChannel = "rmq.accept";
    const string AskChannel = "rmq.boardask";

    static Type? boardType;
    static Type? entryType;
    static Type? dialogType;
    static FieldInfo? entriesField;
    static List<object>? guestEntries;
    static Dictionary<string, string> guestTemplates = new();
    static Faction? viewing;
    internal static bool Installed { get; private set; }

    internal static void Install(Harmony harmony)
    {
        boardType = Bind.Type("GuildFactionAddon.GuildQuestBoardWorldComponent");
        entryType = Bind.Type("GuildFactionAddon.GuildQuestBoardEntry");
        dialogType = Bind.Type("GuildFactionAddon.Dialog_GuildQuestBoard");
        if (boardType == null || entryType == null || dialogType == null)
        {
            Bind.WarnMissing("GuildFactionAddon quest board");
            return;
        }

        entriesField = AccessTools.Field(boardType, "entries");
        Patch(harmony, boardType, "TryRefresh", nameof(RefreshPrefix));
        Patch(harmony, boardType, "RemoveEntry", nameof(RemovePrefix));
        var entries = AccessTools.PropertyGetter(boardType, "Entries");
        if (entries != null)
            harmony.Patch(entries, prefix: new HarmonyMethod(typeof(GuildBoard), nameof(EntriesPrefix)));
        var day = AccessTools.PropertyGetter(boardType, "CurrentDay");
        if (day != null)
            harmony.Patch(day, postfix: new HarmonyMethod(typeof(GuildBoard), nameof(DayPostfix)));
        var ticks = AccessTools.PropertyGetter(boardType, "TicksUntilNextRefresh");
        if (ticks != null)
            harmony.Patch(ticks, postfix: new HarmonyMethod(typeof(GuildBoard), nameof(TicksPostfix)));

        var accept = AccessTools.Method(dialogType, "AcceptEntry");
        if (accept != null)
            harmony.Patch(accept, prefix: new HarmonyMethod(typeof(GuildBoard), nameof(AcceptPrefix)) { priority = Priority.First });
        var preOpen = AccessTools.Method(dialogType, "PreOpen");
        if (preOpen != null)
            harmony.Patch(preOpen, prefix: new HarmonyMethod(typeof(GuildBoard), nameof(PreOpenPrefix)));

        var boardBuilding = Bind.Type("GuildFactionAddon.Building_GuildBoard");
        var gizmos = boardBuilding == null ? null : AccessTools.Method(boardBuilding, "GetGizmos");
        if (gizmos != null)
            harmony.Patch(gizmos, postfix: new HarmonyMethod(typeof(GuildBoard), nameof(BoardGizmosPostfix)));

        PatchCreature(harmony);
        PatchChain(harmony);
        Installed = true;
    }

    internal static void Register()
    {
        if (!Installed || !Multiplayer.Available) return;
        Multiplayer.RegisterWindowRule(dialogType!, "local");
        Multiplayer.RegisterInputChannel(AskChannel, ReceiveAsk);
        Multiplayer.RegisterInputChannel(AcceptChannel, ReceiveAccept);
        Multiplayer.RegisterPlayerHandler(BoardChannel, ReceiveBoard);
    }

    static void Patch(Harmony harmony, Type type, string method, string prefix)
    {
        var target = AccessTools.Method(type, method);
        if (target == null)
        {
            Bind.WarnMissing(type.Name + "." + method);
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(GuildBoard), prefix));
    }

    static void PatchCreature(Harmony harmony)
    {
        var roll = Bind.Type("IsekaiCreatures.Quests.GuildBoard_RollDailyEntries_Patch");
        var postfix = roll == null ? null : AccessTools.Method(roll, "Postfix");
        if (postfix != null)
            harmony.Patch(postfix, prefix: new HarmonyMethod(typeof(GuildBoard), nameof(SkipWhenSeparate)));

        var accept = Bind.Type("IsekaiCreatures.Quests.GuildBoard_AcceptEntry_Patch");
        var prefix = accept == null ? null : AccessTools.Method(accept, "Prefix");
        if (prefix != null)
            harmony.Patch(prefix, prefix: new HarmonyMethod(typeof(GuildBoard), nameof(CreatureAcceptGate)));

        var build = Bind.Method("IsekaiCreatures.Quests.IncidentWorker_IsekaiCreatureQuest", "BuildAndPostQuest");
        if (build != null)
            harmony.Patch(build, prefix: new HarmonyMethod(typeof(GuildBoard), nameof(CreatureMapPrefix)));

        var spawn = Bind.Method("IsekaiCreatures.Quests.QuestPart_IsekaiCreatureQuestSpawn", "SpawnPackOnMap");
        if (spawn != null)
            harmony.Patch(spawn, prefix: new HarmonyMethod(typeof(GuildBoard), nameof(CreatureSpawnPrefix)));
    }

    internal static void CreatureSpawnPrefix(object __instance, ref Map map)
    {
        if (!Colonies.Separate || map == null || !map.IsPlayerHome) return;
        var quest = Bind.Get(__instance, "quest") as Quest;
        var owner = Ownership.OwnerFaction(quest);
        var home = Colonies.HomeMap(owner);
        if (home != null)
            map = home;
    }

    static void PatchChain(Harmony harmony)
    {
        var part = Bind.Type("IsekaiCreatures.Quests.QuestPart_IsekaiCreatureQuestSpawn");
        var chained = part == null ? null : AccessTools.Method(part, "TryPostChainedQuest");
        if (chained != null)
            harmony.Patch(chained, prefix: new HarmonyMethod(typeof(GuildBoard), nameof(ChainPrefix)),
                finalizer: new HarmonyMethod(typeof(GuildBoard), nameof(ScopeFinalizer)));
    }

    internal static bool SkipWhenSeparate() => !Colonies.Separate;

    internal static bool CreatureAcceptGate(ref bool __result)
    {
        if (!Colonies.Separate) return true;
        __result = true;
        return false;
    }

    internal static void CreatureMapPrefix(ref Map map)
    {
        if (!Colonies.Separate) return;
        var faction = Colonies.Generating ?? Colonies.MapFaction(map) ?? Colonies.ActingFaction();
        var home = Colonies.HomeMap(faction);
        if (home != null) map = home;
    }

    internal static void ChainPrefix(object __instance, ref IDisposable? __state)
    {
        __state = null;
        if (!Colonies.Separate) return;
        var quest = Bind.Get(__instance, "quest") as Quest;
        var owner = Ownership.OwnerFaction(quest) ?? Colonies.MapFaction(Bind.Get(__instance, "targetMap") as Map);
        __state = Colonies.Enter(owner);
        var home = Colonies.HomeMap(owner);
        if (home != null)
            Bind.Set(__instance, "targetMap", home);
    }

    internal static void ScopeFinalizer(IDisposable? __state) => __state?.Dispose();

    internal static bool RefreshPrefix(object __instance, bool force, ref bool __result)
    {
        if (!Colonies.Separate) return true;
        var colony = Viewing();
        if (!Colonies.HostSim)
        {
            Multiplayer.SendInput(AskChannel, "ask");
            ShowBoard(__instance, colony);
            __result = false;
            return false;
        }
        __result = RefreshColony(__instance, colony, force);
        ShowBoard(__instance, colony);
        PushBoard(colony);
        return false;
    }

    internal static void EntriesPrefix(object __instance)
    {
        if (!Colonies.Separate) return;
        if (!Colonies.HostSim && guestEntries != null)
        {
            FillBoard(__instance, guestEntries);
            ApplyTemplates(guestTemplates);
            return;
        }
        ShowBoard(__instance, Viewing());
    }

    internal static void DayPostfix(ref int __result)
    {
        if (!Colonies.Separate) return;
        __result = Colonies.ColonyDay(Viewing());
    }

    internal static void TicksPostfix(ref int __result)
    {
        if (!Colonies.Separate) return;
        int now = Colonies.ColonyTicks(Colonies.HomeMap(Viewing()));
        int next = (now / 60000 + 1) * 60000;
        __result = Math.Max(0, next - now);
    }

    internal static bool RemovePrefix(object __instance, object entry)
    {
        if (!Colonies.Separate) return true;
        var colony = Colonies.ActingFaction();
        RemoveSaved(colony, entry);
        ShowBoard(__instance, Viewing());
        return false;
    }

    internal static void PreOpenPrefix()
    {
        if (!Colonies.Separate) return;
        viewing = Colonies.LocalFaction();
        ApplyTemplates(TemplatesOf(viewing));
        if (!Colonies.HostSim)
            Multiplayer.SendInput(AskChannel, "ask");
    }

    internal static bool AcceptPrefix(object entry)
    {
        if (!Colonies.Separate) return true;
        if (entry == null) return false;
        string fp = Fingerprint(entry);
        if (!Colonies.HostSim)
        {
            Multiplayer.SendInput(AcceptChannel, fp);
            return false;
        }
        AcceptFor(Multiplayer.InSession ? Multiplayer.CurrentPlayer : Multiplayer.LocalPlayer, fp, entry);
        return false;
    }

    internal static void BoardGizmosPostfix(Building __instance, ref IEnumerable<Gizmo> __result)
    {
        if (!Colonies.Separate) return;
        var local = Colonies.LocalFaction();
        if (__instance.Faction != local || __instance.Faction == Faction.OfPlayer) return;
        __result = AppendBoardGizmo(__result);
    }

    static IEnumerable<Gizmo> AppendBoardGizmo(IEnumerable<Gizmo> gizmos)
    {
        foreach (var gizmo in gizmos)
            yield return gizmo;
        var icon = AccessTools.Field(Bind.Type("GuildFactionAddon.GuildQuestBoardTextures"), "GizmoIcon")?.GetValue(null) as UnityEngine.Texture2D;
        yield return new Command_Action
        {
            defaultLabel = "GuildFaction_QuestBoard_GizmoLabel".Translate(),
            defaultDesc = "GuildFaction_QuestBoard_GizmoDesc".Translate(),
            icon = icon ?? TexCommand.ForbidOff,
            action = OpenLocalBoard
        };
    }

    static void OpenLocalBoard()
    {
        var guild = Find.FactionManager?.AllFactionsListForReading
            .FirstOrDefault(f => f.def?.defName == GuildDefName());
        if (guild == null)
        {
            Messages.Message("GuildFaction_Board_NoGuild".Translate(), MessageTypeDefOf.RejectInput, historical: false);
            return;
        }
        if (guild.HostileTo(Colonies.LocalFaction()))
        {
            Messages.Message("GuildFaction_Board_GuildHostile".Translate(), MessageTypeDefOf.RejectInput, historical: false);
            return;
        }
        if (dialogType == null) return;
        if (Find.WindowStack.Windows.Any(w => dialogType.IsInstanceOfType(w))) return;
        Find.WindowStack.Add((Window)Activator.CreateInstance(dialogType)!);
    }

    static void ReceiveAsk(int slot, string payload)
    {
        if (!Multiplayer.IsHost) return;
        var colony = Colonies.FactionForPlayer(slot);
        if (colony == null) return;
        var board = BoardInstance();
        if (board == null) return;
        RefreshColony(board, colony, false);
        SendBoard(slot, colony);
    }

    static void ReceiveAccept(int slot, string payload)
    {
        if (!Multiplayer.IsHost || string.IsNullOrEmpty(payload)) return;
        AcceptFor(slot, payload, null);
    }

    static void ReceiveBoard(string payload)
    {
        guestEntries = new List<object>();
        guestTemplates = new Dictionary<string, string>();
        if (string.IsNullOrEmpty(payload) || entryType == null) return;
        foreach (var line in payload.Split('\n'))
        {
            if (string.IsNullOrWhiteSpace(line)) continue;
            var parts = line.Split('|');
            if (parts.Length < 5) continue;
            var entry = Activator.CreateInstance(entryType);
            if (entry == null) continue;
            AccessTools.Field(entryType, "rank")?.SetValue(entry, Enum.ToObject(AccessTools.Field(entryType, "rank")!.FieldType, int.Parse(parts[0])));
            AccessTools.Field(entryType, "pawnKindDefName")?.SetValue(entry, parts[1]);
            AccessTools.Field(entryType, "xpReward")?.SetValue(entry, float.Parse(parts[2], System.Globalization.CultureInfo.InvariantCulture));
            AccessTools.Field(entryType, "silverReward")?.SetValue(entry, float.Parse(parts[3], System.Globalization.CultureInfo.InvariantCulture));
            AccessTools.Field(entryType, "isBounty")?.SetValue(entry, parts[4] == "1");
            guestEntries.Add(entry);
            if (parts.Length > 5 && !string.IsNullOrEmpty(parts[5]))
                guestTemplates[CreatureFingerprint(entry)] = parts[5];
        }
        ApplyTemplates(guestTemplates);
    }

    static void AcceptFor(int slot, string fingerprint, object? liveEntry)
    {
        var colony = Colonies.FactionForPlayer(slot) ?? Colonies.ActingFaction();
        var map = Colonies.HomeMap(colony);
        if (colony == null || map == null || map.mapPawns.FreeColonistsSpawnedCount <= 0)
        {
            Tell(slot, "GuildFaction_QuestBoard_NoMap".Translate(), MessageTypeDefOf.RejectInput);
            return;
        }

        var board = BoardInstance();
        var saved = QuestColonies.Get()?.Board(colony.loadID);
        if (saved == null) return;
        var row = saved.entries.FirstOrDefault(e => e.Fingerprint() == fingerprint);
        if (row == null && liveEntry != null)
            row = saved.entries.FirstOrDefault(e => e.Fingerprint() == Fingerprint(liveEntry));
        if (row == null)
        {
            Tell(slot, "RMQ_ForeignQuest".Translate(), MessageTypeDefOf.RejectInput);
            return;
        }

        using (Colonies.Enter(colony))
        using (Multiplayer.InSession ? Multiplayer.MessagesFor(slot) : null)
        {
            string? templateId = saved.Templates().TryGetValue(CreatureFingerprint(row), out var id) ? id : null;
            bool posted;
            if (!string.IsNullOrEmpty(templateId))
                posted = PostCreature(templateId!, map);
            else
                posted = PostHunt(row, map);

            if (!posted)
            {
                Messages.Message("GuildFaction_QuestBoard_Failed".Translate(), MessageTypeDefOf.NegativeEvent, historical: false);
                return;
            }

            saved.entries.Remove(row);
            var templates = saved.Templates();
            templates.Remove(CreatureFingerprint(row));
            saved.SetTemplates(templates);
            if (board != null)
                ShowBoard(board, Colonies.LocalFaction());
            PushBoard(colony);
            Messages.Message("GuildFaction_QuestBoard_Posted".Translate(), MessageTypeDefOf.PositiveEvent, historical: false);
        }
    }

    static bool PostHunt(BoardEntrySave row, Map map)
    {
        var kind = DefDatabase<PawnKindDef>.GetNamedSilentFail(row.kind);
        if (kind == null) return false;
        var rankType = Bind.Type("IsekaiLeveling.Quests.QuestRank");
        if (rankType == null) return false;
        var rank = Enum.ToObject(rankType, row.rank);
        Bind.CallStatic("IsekaiLeveling.Quests.IncidentWorker_IsekaiHunt", "CreateHuntQuest",
            kind, rank, row.xp, row.silver, map, row.bounty);
        return true;
    }

    static bool PostCreature(string templateId, Map map)
    {
        var registry = Bind.Type("IsekaiCreatures.Quests.IsekaiCreatureQuestRegistry");
        var all = AccessTools.Field(registry, "All")?.GetValue(null) as IEnumerable;
        if (all == null) return false;
        object? template = null;
        foreach (var item in all)
        {
            if (Bind.Get(item, "id") as string == templateId)
            {
                template = item;
                break;
            }
        }
        if (template == null) return false;
        return Bind.CallStatic("IsekaiCreatures.Quests.IncidentWorker_IsekaiCreatureQuest", "BuildAndPostQuest", template, map) is true;
    }

    static bool RefreshColony(object board, Faction colony, bool force)
    {
        var saved = QuestColonies.Get()?.Board(colony.loadID);
        if (saved == null) return false;
        int day = Colonies.ColonyDay(colony);
        if (!force && day == saved.lastRefreshDay) return false;
        var map = Colonies.HomeMap(colony);
        if (map == null) return false;

        saved.entries.Clear();
        var templates = new Dictionary<string, string>();
        using (Colonies.Enter(colony))
        {
            RollGuild(saved, map, colony);
            RollCreatures(saved, templates, map);
        }
        saved.SetTemplates(templates);
        saved.lastRefreshDay = day;
        ShowBoard(board, colony);
        return true;
    }

    static void RollGuild(BoardSave saved, Map map, Faction colony)
    {
        int minRank = MinRank();
        int maxRank = MaxRank(map);
        if (maxRank < minRank) maxRank = minRank;
        int goodwill = GuildGoodwill(colony);
        for (int i = 0; i < 5; i++)
        {
            int rank = RollRank(minRank, maxRank, goodwill);
            bool bounty = rank >= 3 && Rand.Chance(0.40f);
            var kind = bounty
                ? Bind.CallStatic("IsekaiLeveling.Quests.IncidentWorker_IsekaiHunt", "SelectHostilePawnForRank", RankObj(rank)) as PawnKindDef
                : Bind.CallStatic("IsekaiLeveling.Quests.IncidentWorker_IsekaiHunt", "SelectCreatureForRank", RankObj(rank), 0f) as PawnKindDef;
            if (kind == null && bounty)
            {
                bounty = false;
                kind = Bind.CallStatic("IsekaiLeveling.Quests.IncidentWorker_IsekaiHunt", "SelectCreatureForRank", RankObj(rank), 0f) as PawnKindDef;
            }
            if (kind == null) continue;
            float xp = Bind.CallStatic("IsekaiLeveling.Quests.IncidentWorker_IsekaiHunt", "CalculateXPReward", RankObj(rank), kind.combatPower) is float xpValue ? xpValue : 0f;
            float silver = Bind.CallStatic("IsekaiLeveling.Quests.IncidentWorker_IsekaiHunt", "CalculateSilverReward", RankObj(rank), kind.combatPower) is float silverValue ? silverValue : 0f;
            saved.entries.Add(new BoardEntrySave
            {
                rank = rank,
                kind = kind.defName,
                xp = xp,
                silver = silver,
                bounty = bounty
            });
        }
    }

    static void RollCreatures(BoardSave saved, Dictionary<string, string> templates, Map map)
    {
        var registry = Bind.Type("IsekaiCreatures.Quests.IsekaiCreatureQuestRegistry");
        if (registry == null) return;
        if (AccessTools.Field(registry, "All")?.GetValue(null) is not IList all) return;
        int maxRank = MaxRank(map);
        int minRank = Math.Min(MinRank(), maxRank);
        var eligible = new List<object>();
        foreach (var item in all)
        {
            if (item == null) continue;
            if (Bind.Get(item, "chainOnly") is true) continue;
            int tier = TierRank(Bind.Get(item, "tier") as string);
            if (tier >= minRank && tier <= maxRank)
                eligible.Add(item);
        }
        if (eligible.Count == 0) return;
        int want = Rand.RangeInclusive(2, 5);
        for (int i = 0; i < want; i++)
        {
            int picked = RollCreatureRank(minRank, maxRank);
            var matching = eligible.Where(t => TierRank(Bind.Get(t, "tier") as string) == picked).ToList();
            var template = matching.Count > 0 ? matching.RandomElement() : eligible.RandomElement();
            if (Bind.Get(template, "spawnPack") is not IList pack || pack.Count == 0) continue;
            string kind = Bind.Get(pack[0], "kindDefName") as string ?? "";
            if (kind == "__WYVERN_RANDOM__") kind = "IsekaiWyvern_Rock";
            if (DefDatabase<PawnKindDef>.GetNamedSilentFail(kind) == null) continue;
            int rank = TierRank(Bind.Get(template, "tier") as string);
            float silverBase = Bind.Get(template, "silverReward") is int silverInt ? silverInt : 0f;
            float silver = silverBase * TierMultiplier(Bind.Get(template, "tier") as string);
            float xp = XpForTier(Bind.Get(template, "tier") as string);
            bool bounty = pack.Count == 1 && Bind.Get(pack[0], "count") is int count && count == 1;
            var row = new BoardEntrySave { rank = rank, kind = kind, xp = xp, silver = silver, bounty = bounty };
            if (templates.ContainsKey(CreatureFingerprint(row))) continue;
            saved.entries.Add(row);
            templates[CreatureFingerprint(row)] = Bind.Get(template, "id") as string ?? "";
        }
    }

    static void ShowBoard(object board, Faction colony)
    {
        if (entriesField == null || entryType == null) return;
        var saved = QuestColonies.Get()?.Board(colony.loadID);
        if (saved == null) return;
        var list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(entryType))!;
        foreach (var row in saved.entries)
        {
            var entry = Activator.CreateInstance(entryType);
            if (entry == null) continue;
            var rankField = AccessTools.Field(entryType, "rank");
            rankField?.SetValue(entry, Enum.ToObject(rankField.FieldType, row.rank));
            AccessTools.Field(entryType, "pawnKindDefName")?.SetValue(entry, row.kind);
            AccessTools.Field(entryType, "xpReward")?.SetValue(entry, row.xp);
            AccessTools.Field(entryType, "silverReward")?.SetValue(entry, row.silver);
            AccessTools.Field(entryType, "isBounty")?.SetValue(entry, row.bounty);
            list.Add(entry);
        }
        FillBoard(board, list);
        ApplyTemplates(saved.Templates());
    }

    static void FillBoard(object board, IList source)
    {
        if (entriesField == null) return;
        if (entriesField.GetValue(board) is not IList list)
        {
            list = (IList)Activator.CreateInstance(typeof(List<>).MakeGenericType(entryType!))!;
            entriesField.SetValue(board, list);
        }
        list.Clear();
        foreach (var entry in source)
            list.Add(entry);
    }

    static void RemoveSaved(Faction colony, object entry)
    {
        var saved = QuestColonies.Get()?.Board(colony.loadID);
        if (saved == null) return;
        string fp = Fingerprint(entry);
        var removed = saved.entries.Where(e => e.Fingerprint() == fp).ToList();
        saved.entries.RemoveAll(e => e.Fingerprint() == fp);
        var templates = saved.Templates();
        foreach (var row in removed)
            templates.Remove(CreatureFingerprint(row));
        saved.SetTemplates(templates);
    }

    static void PushBoard(Faction colony)
    {
        if (!Multiplayer.InSession || !Multiplayer.IsHost) return;
        foreach (var player in Multiplayer.Players)
        {
            if (Colonies.FactionForPlayer(player.Slot) == colony)
                SendBoard(player.Slot, colony);
        }
    }

    static void SendBoard(int slot, Faction colony)
    {
        var saved = QuestColonies.Get()?.Board(colony.loadID);
        if (saved == null) return;
        var templates = saved.Templates();
        var lines = new List<string>();
        foreach (var row in saved.entries)
        {
            templates.TryGetValue(CreatureFingerprint(row), out var id);
            lines.Add(string.Join("|",
                row.rank,
                row.kind,
                row.xp.ToString(System.Globalization.CultureInfo.InvariantCulture),
                row.silver.ToString(System.Globalization.CultureInfo.InvariantCulture),
                row.bounty ? "1" : "0",
                id ?? ""));
        }
        Multiplayer.SendToPlayer(slot, BoardChannel, string.Join("\n", lines));
    }

    static void ApplyTemplates(Dictionary<string, string> templates)
    {
        var compType = Bind.Type("IsekaiCreatures.IsekaiCreaturesGameComponent");
        if (compType == null) return;
        var get = AccessTools.Method(compType, "Get");
        var comp = get?.Invoke(null, null);
        if (comp == null) return;
        if (AccessTools.Field(compType, "guildBoardEntryToTemplate")?.GetValue(comp) is Dictionary<string, string> dict)
        {
            dict.Clear();
            foreach (var pair in templates)
                dict[pair.Key] = pair.Value;
        }
    }

    static Dictionary<string, string> TemplatesOf(Faction colony) =>
        QuestColonies.Get()?.Board(colony.loadID).Templates() ?? new Dictionary<string, string>();

    static Faction Viewing() => viewing ?? Colonies.LocalFaction();

    static object? BoardInstance() => AccessTools.Method(boardType, "Get")?.Invoke(null, null);

    static string Fingerprint(object entry)
    {
        int rank = Convert.ToInt32(AccessTools.Field(entry.GetType(), "rank")?.GetValue(entry) ?? 0);
        string kind = AccessTools.Field(entry.GetType(), "pawnKindDefName")?.GetValue(entry) as string ?? "";
        float xp = AccessTools.Field(entry.GetType(), "xpReward")?.GetValue(entry) is float x ? x : 0f;
        float silver = AccessTools.Field(entry.GetType(), "silverReward")?.GetValue(entry) is float s ? s : 0f;
        return $"{rank}|{kind}|{UnityEngine.Mathf.RoundToInt(silver)}|{UnityEngine.Mathf.RoundToInt(xp)}";
    }

    static string CreatureFingerprint(object entry)
    {
        var rank = AccessTools.Field(entry.GetType(), "rank")?.GetValue(entry);
        string kind = AccessTools.Field(entry.GetType(), "pawnKindDefName")?.GetValue(entry) as string ?? "";
        float xp = AccessTools.Field(entry.GetType(), "xpReward")?.GetValue(entry) is float x ? x : 0f;
        float silver = AccessTools.Field(entry.GetType(), "silverReward")?.GetValue(entry) is float s ? s : 0f;
        return $"{rank}|{kind}|{UnityEngine.Mathf.RoundToInt(silver)}|{UnityEngine.Mathf.RoundToInt(xp)}";
    }

    static string CreatureFingerprint(BoardEntrySave row)
    {
        var rankType = Bind.Type("IsekaiLeveling.Quests.QuestRank");
        string rank = rankType == null ? row.rank.ToString() : Enum.ToObject(rankType, row.rank).ToString() ?? row.rank.ToString();
        return $"{rank}|{row.kind}|{UnityEngine.Mathf.RoundToInt(row.silver)}|{UnityEngine.Mathf.RoundToInt(row.xp)}";
    }

    static int MinRank()
    {
        var settings = AccessTools.Property(Bind.Type("IsekaiLeveling.IsekaiMod"), "Settings")?.GetValue(null);
        int floor = settings == null ? 0 : Convert.ToInt32(Bind.Get(settings, "MinQuestRank") ?? 0);
        return Math.Clamp(floor, 0, 8);
    }

    static int MaxRank(Map map)
    {
        var method = AccessTools.Method(boardType, "DetermineMaxRank");
        if (method?.Invoke(null, new object[] { map }) is { } rank)
            return Convert.ToInt32(rank);
        return 0;
    }

    static int GuildGoodwill(Faction colony)
    {
        var guild = Find.FactionManager?.AllFactionsListForReading.FirstOrDefault(f => f.def?.defName == GuildDefName());
        return guild?.GoodwillWith(colony) ?? 0;
    }

    static int RollRank(int min, int max, int goodwill)
    {
        float bonus = 1f + Math.Clamp(goodwill, 0, 100) * 0.01f;
        float total = 0f;
        var weights = new float[max + 1];
        for (int i = min; i <= max; i++)
        {
            float w = 50f - i * 5f;
            if (i >= 3) w *= bonus;
            weights[i] = w;
            total += w;
        }
        float roll = Rand.Range(0f, total);
        float cum = 0f;
        for (int i = min; i <= max; i++)
        {
            cum += weights[i];
            if (roll <= cum) return i;
        }
        return max;
    }

    static int RollCreatureRank(int min, int max)
    {
        int cap = Math.Min(max, 8);
        int floor = Math.Clamp(min, 0, cap);
        float total = 0f;
        var weights = new float[cap + 1];
        for (int i = floor; i <= cap; i++)
        {
            weights[i] = Math.Max(0.2f, 100f * (float)Math.Pow(0.5, i));
            total += weights[i];
        }
        float roll = Rand.Range(0f, total);
        float cum = 0f;
        for (int i = floor; i <= cap; i++)
        {
            cum += weights[i];
            if (roll <= cum) return i;
        }
        return cap;
    }

    static int TierRank(string? tier) => tier switch
    {
        "F" => 0, "E" => 1, "D" => 2, "C" => 3, "B" => 4, "A" => 5, "S" => 6, "SS" => 7, "SSS" => 8, "Nation" => 8,
        _ => 0
    };

    static float TierMultiplier(string? tier) => Bind.CallStatic("IsekaiCreatures.Quests.IsekaiCreatureQuestRegistry", "GetTierMultiplier", tier) is float value ? value : 1f;

    static float XpForTier(string? tier)
    {
        var value = Bind.CallStatic("IsekaiCreatures.Quests.IsekaiQuestNarrative", "GetXpForTier", tier);
        return value == null ? 0f : Convert.ToSingle(value);
    }

    static string GuildDefName() =>
        Bind.Field("GuildFactionAddon.GuildRosterWorldComponent", "GuildFactionDefName")?.GetValue(null) as string
        ?? "GuildFaction_AdventurersGuild";

    static object RankObj(int rank)
    {
        var type = Bind.Type("IsekaiLeveling.Quests.QuestRank")!;
        return Enum.ToObject(type, rank);
    }

    static void Tell(int slot, string text, MessageTypeDef type)
    {
        using (Multiplayer.InSession ? Multiplayer.MessagesFor(slot) : null)
            Messages.Message(text, type, historical: false);
    }
}
