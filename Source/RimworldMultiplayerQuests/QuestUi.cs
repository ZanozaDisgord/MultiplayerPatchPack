using HarmonyLib;
using RimWorld;
using RimworldMultiplayer.Api;
using Verse;

namespace RimworldMultiplayerQuests;

internal static class QuestUi
{
    internal static void Install(Harmony harmony)
    {
        harmony.Patch(AccessTools.Method(typeof(QuestManager), nameof(QuestManager.Add)),
            postfix: new HarmonyMethod(typeof(QuestUi), nameof(QuestAdded)));
        // Multiplayer переписывает владельца в Accept с приоритетом 801, поэтому отказ должен идти раньше.
        harmony.Patch(AccessTools.Method(typeof(Quest), nameof(Quest.Accept)),
            prefix: new HarmonyMethod(typeof(QuestUi), nameof(AcceptPrefix)) { priority = Priority.First + 20 });
        harmony.Patch(AccessTools.Method(typeof(QuestUtility), nameof(QuestUtility.CanAcceptQuest)),
            prefix: new HarmonyMethod(typeof(QuestUi), nameof(CanAcceptPrefix)) { priority = Priority.First });
        harmony.Patch(AccessTools.Method(typeof(MainTabWindow_Quests), "ShouldListNow"),
            postfix: new HarmonyMethod(typeof(QuestUi), nameof(ShouldListPostfix)) { priority = Priority.Last });
        harmony.Patch(AccessTools.Method(typeof(MainTabWindow_Quests), "SortQuestsByTab"),
            postfix: new HarmonyMethod(typeof(QuestUi), nameof(SortQuestsPostfix)) { priority = Priority.Last });
        harmony.Patch(AccessTools.Method(typeof(MainTabWindow_Quests), nameof(MainTabWindow_Quests.DoWindowContents)),
            prefix: new HarmonyMethod(typeof(QuestUi), nameof(QuestWindowPrefix)) { priority = Priority.First });
        harmony.Patch(AccessTools.Method(typeof(Alert_QuestExpiresSoon), nameof(Alert_QuestExpiresSoon.GetReport)),
            postfix: new HarmonyMethod(typeof(QuestUi), nameof(QuestAlertPostfix)) { priority = Priority.Last });
        harmony.Patch(AccessTools.PropertyGetter(typeof(Letter), nameof(Letter.CanShowInLetterStack)),
            postfix: new HarmonyMethod(typeof(QuestUi), nameof(LetterPostfix)) { priority = Priority.Last });
        harmony.Patch(AccessTools.PropertyGetter(typeof(Find), nameof(Find.AnyPlayerHomeMap)),
            postfix: new HarmonyMethod(typeof(QuestUi), nameof(AnyHomePostfix)));
        harmony.Patch(AccessTools.Method(typeof(IncidentWorker), nameof(IncidentWorker.TryExecute)),
            prefix: new HarmonyMethod(typeof(QuestUi), nameof(IncidentPrefix)),
            finalizer: new HarmonyMethod(typeof(QuestUi), nameof(IncidentFinalizer)));
        InstallOverview(harmony);
    }

    static void InstallOverview(Harmony harmony)
    {
        PatchPostfix(harmony, "ColonyTogether.ColonyQuestOverview", "Visible", nameof(OverviewVisiblePostfix));
        PatchPostfix(harmony, "ColonyTogether.ColonyQuestOverview", "CanTake", nameof(CanTakePostfix));
        PatchPrefix(harmony, "ColonyTogether.ColonyQuestOverview", "Take", nameof(TakePrefix));
        PatchPrefix(harmony, "ColonyTogether.ColonyQuestOverview", "TakeFor", nameof(TakeForPrefix));
        PatchPrefix(harmony, "ColonyTogether.ColonyQuests", "RequireOrTake", nameof(RequireOrTakePrefix));
        PatchSkip(harmony, "ColonyTogether.ColonyQuestOverviewFilter", "Prefix");
        PatchSkip(harmony, "ColonyTogether.ColonyQuestOverviewFilter", "Postfix");
    }

    static void PatchSkip(Harmony harmony, string typeName, string method)
    {
        var target = Bind.Method(typeName, method);
        if (target == null)
        {
            Bind.WarnMissing(typeName + "." + method);
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(QuestUi), nameof(HideOverviewPrefix)) { priority = Priority.First });
    }

    static void PatchPostfix(Harmony harmony, string typeName, string method, string patch)
    {
        var target = Bind.Method(typeName, method);
        if (target == null)
        {
            Bind.WarnMissing(typeName + "." + method);
            return;
        }
        harmony.Patch(target, postfix: new HarmonyMethod(typeof(QuestUi), patch) { priority = Priority.Last });
    }

    static void PatchPrefix(Harmony harmony, string typeName, string method, string patch)
    {
        var target = Bind.Method(typeName, method);
        if (target == null)
        {
            Bind.WarnMissing(typeName + "." + method);
            return;
        }
        harmony.Patch(target, prefix: new HarmonyMethod(typeof(QuestUi), patch) { priority = Priority.First });
    }

    internal static void QuestAdded(Quest quest) => Ownership.StampNew(quest);

    internal static bool AcceptPrefix(Quest __instance) => AllowActing(__instance);

    internal static bool CanAcceptPrefix(Quest quest, ref AcceptanceReport __result)
    {
        if (AllowActing(quest)) return true;
        __result = "RMQ_ForeignQuest".Translate();
        return false;
    }

    internal static void OverviewVisiblePostfix(Quest quest, ref bool __result)
    {
        if (!__result || !Colonies.Separate) return;
        if (!Ownership.VisibleLocal(quest))
            __result = false;
    }

    internal static void CanTakePostfix(Quest quest, ref bool __result)
    {
        if (!__result || !Colonies.Separate) return;
        if (!Ownership.VisibleActing(quest))
            __result = false;
    }

    internal static bool TakePrefix(Quest quest) => AllowActing(quest);

    internal static bool TakeForPrefix(Quest quest, int player) => AllowPlayer(quest, player);

    internal static bool RequireOrTakePrefix(Quest quest, int player)
    {
        if (AllowPlayer(quest, player)) return true;
        // Пропуск проверки Multiplayer всё равно пустил бы принятие дальше.
        throw new InvalidOperationException("RMQ_ForeignQuest");
    }

    static bool AllowActing(Quest? quest)
    {
        if (!Colonies.Separate || quest == null) return true;
        if (Ownership.VisibleActing(quest)) return true;
        Refuse();
        return false;
    }

    static bool AllowPlayer(Quest? quest, int player)
    {
        if (!Colonies.Separate || quest == null) return true;
        var faction = Colonies.FactionForPlayer(player);
        if (faction == null || Ownership.VisibleTo(quest, faction)) return true;
        Refuse();
        return false;
    }

    static void Refuse()
    {
        Messages.Message("RMQ_ForeignQuest".Translate(), MessageTypeDefOf.RejectInput, historical: false);
    }

    internal static void ShouldListPostfix(Quest quest, ref bool __result)
    {
        if (!__result || !Colonies.Separate) return;
        if (!Ownership.VisibleLocal(quest))
            __result = false;
    }

    internal static void QuestWindowPrefix(MainTabWindow_Quests __instance)
    {
        if (!Colonies.Separate) return;
        LockOwnColonyView();
        ClearForeignSelection(__instance);
    }

    internal static void SortQuestsPostfix(MainTabWindow_Quests __instance)
    {
        if (!Colonies.Separate) return;
        LockOwnColonyView();
        if (ShownQuests?.GetValue(null) is List<Quest> shown)
            shown.RemoveAll(quest => quest == null || !Ownership.VisibleLocal(quest));
        ClearForeignSelection(__instance);
    }

    internal static void QuestAlertPostfix(Alert_QuestExpiresSoon __instance, ref AlertReport __result)
    {
        if (!Colonies.Separate || !__result.active) return;
        var quest = AccessTools.Property(typeof(Alert_QuestExpiresSoon), "QuestExpiring")?.GetValue(__instance) as Quest
            ?? AccessTools.Field(typeof(Alert_QuestExpiresSoon), "questExpiring")?.GetValue(__instance) as Quest;
        if (quest != null && !Ownership.VisibleLocal(quest))
            __result = AlertReport.Inactive;
    }

    internal static bool HideOverviewPrefix() => !Colonies.Separate;

    static readonly System.Reflection.FieldInfo? ShownQuests =
        AccessTools.Field(typeof(MainTabWindow_Quests), "tmpQuestsToShow");
    static readonly System.Reflection.FieldInfo? SelectedQuest =
        AccessTools.Field(typeof(MainTabWindow_Quests), "selected");

    static void ClearForeignSelection(MainTabWindow_Quests window)
    {
        if (SelectedQuest?.GetValue(window) is Quest quest && !Ownership.VisibleLocal(quest))
            SelectedQuest.SetValue(window, null);
    }

    static void LockOwnColonyView()
    {
        var overview = Bind.Type("ColonyTogether.ColonyQuestOverview");
        AccessTools.Property(overview, "OwnOnly")?.SetValue(null, true);
    }

    internal static void LetterPostfix(Letter __instance, ref bool __result)
    {
        if (!__result || !Colonies.Separate) return;
        var quest = LetterQuest(__instance);
        if (quest != null && !Ownership.VisibleLocal(quest))
            __result = false;
    }

    internal static void AnyHomePostfix(ref Map __result)
    {
        if (!Colonies.Separate) return;
        if (Colonies.RewardMap != null)
            __result = Colonies.RewardMap;
    }

    internal static void IncidentPrefix(IncidentParms parms, ref IDisposable? __state)
    {
        __state = null;
        if (!Colonies.Separate || parms?.target is not Map map) return;
        var faction = Colonies.MapFaction(map);
        if (faction != null)
            __state = Colonies.Enter(faction);
    }

    internal static void IncidentFinalizer(IDisposable? __state) => __state?.Dispose();

    static Quest? LetterQuest(Letter letter)
    {
        if (letter is ChoiceLetter choice && choice.quest != null)
            return choice.quest;
        for (var type = letter.GetType(); type != null; type = type.BaseType)
        {
            var field = AccessTools.Field(type, "quest");
            if (field?.GetValue(letter) is Quest quest)
                return quest;
        }
        return null;
    }
}
