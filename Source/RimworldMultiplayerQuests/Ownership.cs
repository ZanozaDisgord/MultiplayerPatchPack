using System.Reflection;
using HarmonyLib;
using RimWorld;
using RimWorld.Planet;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerQuests;

internal static class Ownership
{
    static string? prefix;
    static MethodInfo? tagged;
    static MethodInfo? mpOwner;
    static MethodInfo? isShared;
    static bool discovered;
    static int stamped;

    internal static int Stamped => stamped;

    internal static void Discover()
    {
        if (discovered && prefix != null) return;
        discovered = true;
        var rules = Bind.Type("ColonyTogether.ColonyQuestRules");
        tagged = rules == null ? null : AccessTools.Method(rules, "Tagged");
        var quests = Bind.Type("ColonyTogether.ColonyQuests");
        mpOwner = quests == null ? null : AccessTools.Method(quests, "Owner", new[] { typeof(Quest) });
        var shared = Bind.Type("ColonyTogether.SharedQuests");
        isShared = shared == null ? null : AccessTools.Method(shared, "IsShared", new[] { typeof(Quest) });

        if (prefix == null && Find.QuestManager != null)
        {
            foreach (var quest in Find.QuestManager.QuestsListForReading)
            {
                var learned = PrefixFrom(quest);
                if (learned != null)
                {
                    prefix = learned;
                    break;
                }
            }
        }

        if (prefix == null)
            prefix = PrefixFromAssembly();
    }

    internal static void StampNew(Quest? quest)
    {
        if (quest == null || !Colonies.Separate) return;
        Discover();
        if (IsTower(quest))
        {
            MakeShared(quest);
            return;
        }
        if (IsShared(quest)) return;
        if (ReadOwner(quest) >= 0)
        {
            Remember(quest, ReadOwner(quest));
            return;
        }
        var faction = InferFaction(quest) ?? Colonies.HostFaction();
        WriteOwner(quest, faction);
    }

    internal static void AssignExisting()
    {
        if (!Colonies.Separate || Find.QuestManager == null) return;
        Discover();
        stamped = 0;
        foreach (var quest in Find.QuestManager.QuestsListForReading.ToList())
        {
            if (quest == null) continue;
            if (IsTower(quest))
            {
                MakeShared(quest);
                continue;
            }
            if (IsShared(quest)) continue;
            int owner = ReadOwner(quest);
            if (owner >= 0)
            {
                Remember(quest, owner);
                continue;
            }
            var faction = InferFaction(quest) ?? Colonies.HostFaction();
            WriteOwner(quest, faction);
            stamped++;
        }
        Log.Message(Bind.Log + "Assigned colony owners to " + stamped + " previously unowned quests.");
    }

    internal static int ReadOwner(Quest? quest)
    {
        if (quest == null) return -1;
        Discover();
        if (mpOwner != null)
        {
            try
            {
                int owner = (int)(mpOwner.Invoke(null, new object[] { quest }) ?? -1);
                if (owner >= 0) return owner;
            }
            catch
            {
                // Fall through to the local tag and the saved map.
            }
        }
        if (quest.tags != null && prefix != null)
        {
            foreach (var tag in quest.tags)
            {
                int parsed = ParseTag(tag);
                if (parsed >= 0) return parsed;
            }
        }
        return QuestColonies.Get()?.OwnerOf(quest.id) ?? -1;
    }

    internal static Faction? OwnerFaction(Quest? quest)
    {
        int owner = ReadOwner(quest);
        if (owner < 0) return null;
        return Find.FactionManager?.AllFactionsListForReading.FirstOrDefault(f => f.loadID == owner);
    }

    internal static bool VisibleTo(Quest? quest, Faction? viewer)
    {
        if (quest == null) return false;
        if (!Colonies.Separate) return true;
        if (IsTower(quest) || IsShared(quest)) return true;
        int owner = ReadOwner(quest);
        if (owner < 0)
            return viewer != null && viewer == Colonies.HostFaction();
        return viewer != null && viewer.loadID == owner;
    }

    internal static bool VisibleLocal(Quest? quest) => VisibleTo(quest, Colonies.LocalFaction());

    internal static bool VisibleActing(Quest? quest) => VisibleTo(quest, Colonies.ActingFaction());

    internal static bool IsTower(Quest? quest)
    {
        if (quest == null) return false;
        var tower = TowerQuest();
        if (tower != null && tower == quest) return true;
        string? root = quest.root?.defName;
        if (root != "IsekaiDungeons_SurveyQuestScript") return false;
        string towerName = "IsekaiDungeons.Quest.Tower.Name".CanTranslate()
            ? "IsekaiDungeons.Quest.Tower.Name".Translate().ToString()
            : "";
        return !string.IsNullOrEmpty(towerName) && quest.name == towerName;
    }

    internal static bool IsShared(Quest? quest)
    {
        if (quest == null || isShared == null) return false;
        try { return isShared.Invoke(null, new object[] { quest }) is true; }
        catch { return false; }
    }

    static Quest? TowerQuest()
    {
        var type = Bind.Type("IsekaiDungeons.TowerComponent");
        if (type == null || Current.Game == null) return null;
        var component = Current.Game.components?.FirstOrDefault(c => type.IsInstanceOfType(c));
        return Bind.Get(component, "towerQuest") as Quest;
    }

    static Faction? InferFaction(Quest quest)
    {
        if (Colonies.Generating != null) return Colonies.Generating;
        var fromParts = FactionFromQuest(quest);
        if (fromParts != null) return fromParts;
        if (Multiplayer.InSession)
        {
            var acting = Colonies.FactionForPlayer(Multiplayer.CurrentPlayer);
            if (acting != null) return acting;
        }
        return null;
    }

    static Faction? FactionFromQuest(Quest quest)
    {
        if (quest.PartsListForReading != null)
        {
            foreach (var part in quest.PartsListForReading)
            {
                if (part == null) continue;
                foreach (var field in part.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    if (field.FieldType == typeof(Map) && field.GetValue(part) is Map map)
                    {
                        var faction = Colonies.MapFaction(map) ?? (map.IsPlayerHome ? Colonies.MapFaction(map) : null);
                        if (faction != null) return faction;
                        if (map.IsPlayerHome)
                        {
                            var home = Colonies.MapFaction(map);
                            if (home != null) return home;
                        }
                    }
                    if (typeof(MapParent).IsAssignableFrom(field.FieldType) && field.GetValue(part) is MapParent parent)
                    {
                        var faction = Colonies.MapFaction(parent.Map);
                        if (faction != null) return faction;
                    }
                }
            }
        }

        foreach (var target in quest.QuestLookTargets)
        {
            if (target.Map != null)
            {
                var faction = Colonies.MapFaction(target.Map);
                if (faction != null) return faction;
            }
        }
        return null;
    }

    static void WriteOwner(Quest quest, Faction faction)
    {
        Discover();
        Remember(quest, faction.loadID);
        if (prefix == null) return;
        quest.tags ??= new List<string>();
        quest.tags.RemoveAll(tag => ParseTag(tag) >= 0);
        quest.tags.Add(prefix + faction.loadID);
    }

    static void MakeShared(Quest quest)
    {
        Remember(quest, -1);
        if (quest.tags == null || prefix == null) return;
        quest.tags.RemoveAll(tag => ParseTag(tag) >= 0);
    }

    static void Remember(Quest quest, int owner) => QuestColonies.Get()?.SetOwner(quest.id, owner);

    static string? PrefixFrom(Quest quest)
    {
        if (quest.tags == null) return null;
        foreach (var tag in quest.tags)
        {
            int owner = InvokeTagged(tag);
            if (owner < 0) continue;
            string suffix = owner.ToString();
            if (tag.EndsWith(suffix, StringComparison.Ordinal))
                return tag.Substring(0, tag.Length - suffix.Length);
        }
        return null;
    }

    static string? PrefixFromAssembly()
    {
        var mp = AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a => a.GetName().Name == "ColonyTogether.Prototype");
        if (mp == null || tagged == null) return null;
        Type[] types;
        try { types = mp.GetTypes(); }
        catch (ReflectionTypeLoadException ex) { types = ex.Types.Where(t => t != null).Cast<Type>().ToArray(); }
        foreach (var type in types)
        {
            foreach (var field in type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
            {
                if (field.FieldType != typeof(string)) continue;
                if (field.GetValue(null) is not string value || value.Length == 0 || value.Length > 40) continue;
                if (InvokeTagged(value + "0") == 0)
                    return value;
            }
        }
        return null;
    }

    static int ParseTag(string? tag)
    {
        if (string.IsNullOrEmpty(tag)) return -1;
        int marked = InvokeTagged(tag);
        if (marked >= 0) return marked;
        if (prefix != null && tag.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            && int.TryParse(tag.Substring(prefix.Length), out int owner))
            return owner;
        return -1;
    }

    static int InvokeTagged(string tag)
    {
        if (tagged == null) return -1;
        try { return (int)(tagged.Invoke(null, new object[] { tag }) ?? -1); }
        catch { return -1; }
    }
}
