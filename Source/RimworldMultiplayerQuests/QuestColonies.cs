using Verse;

namespace RimworldMultiplayerQuests;

public class QuestColonies : GameComponent
{
    Dictionary<int, int> owners = new();
    Dictionary<int, int> huntTicks = new();
    List<BoardSave> boards = new();

    public QuestColonies(Game game)
    {
    }

    public static QuestColonies? Get() => Current.Game?.GetComponent<QuestColonies>();

    public int OwnerOf(int questId) => owners.TryGetValue(questId, out int owner) ? owner : -1;

    public void SetOwner(int questId, int owner) => owners[questId] = owner;

    public int HuntTick(int factionId) => huntTicks.TryGetValue(factionId, out int tick) ? tick : -1;

    public void SetHuntTick(int factionId, int tick) => huntTicks[factionId] = tick;

    public BoardSave Board(int factionId)
    {
        var board = boards.FirstOrDefault(b => b.factionId == factionId);
        if (board != null) return board;
        board = new BoardSave { factionId = factionId };
        boards.Add(board);
        return board;
    }

    public override void FinalizeInit()
    {
        Ownership.AssignExisting();
    }

    public override void LoadedGame()
    {
        Ownership.AssignExisting();
    }

    public override void ExposeData()
    {
        Scribe_Collections.Look(ref owners, "questOwners", LookMode.Value, LookMode.Value);
        Scribe_Collections.Look(ref huntTicks, "huntTicks", LookMode.Value, LookMode.Value);
        Scribe_Collections.Look(ref boards, "boards", LookMode.Deep);
        owners ??= new Dictionary<int, int>();
        huntTicks ??= new Dictionary<int, int>();
        boards ??= new List<BoardSave>();
    }
}

public class BoardSave : IExposable
{
    public int factionId;
    public int lastRefreshDay = -1;
    public List<BoardEntrySave> entries = new();
    public List<string> templateKeys = new();
    public List<string> templateIds = new();

    public void ExposeData()
    {
        Scribe_Values.Look(ref factionId, "factionId");
        Scribe_Values.Look(ref lastRefreshDay, "lastRefreshDay", -1);
        Scribe_Collections.Look(ref entries, "entries", LookMode.Deep);
        Scribe_Collections.Look(ref templateKeys, "templateKeys", LookMode.Value);
        Scribe_Collections.Look(ref templateIds, "templateIds", LookMode.Value);
        templateKeys ??= new List<string>();
        templateIds ??= new List<string>();
        entries ??= new List<BoardEntrySave>();
        templateKeys ??= new List<string>();
        templateIds ??= new List<string>();
    }

    public Dictionary<string, string> Templates()
    {
        var map = new Dictionary<string, string>();
        int n = Math.Min(templateKeys.Count, templateIds.Count);
        for (int i = 0; i < n; i++)
            map[templateKeys[i]] = templateIds[i];
        return map;
    }

    public void SetTemplates(Dictionary<string, string> map)
    {
        templateKeys = map.Keys.ToList();
        templateIds = map.Values.ToList();
    }
}

public class BoardEntrySave : IExposable
{
    public int rank;
    public string? kind = "";
    public float xp;
    public float silver;
    public bool bounty;

    public void ExposeData()
    {
        Scribe_Values.Look(ref rank, "rank");
        Scribe_Values.Look(ref kind, "kind");
        kind ??= "";
        Scribe_Values.Look(ref xp, "xp");
        Scribe_Values.Look(ref silver, "silver");
        Scribe_Values.Look(ref bounty, "bounty");
    }

    public string Fingerprint() =>
        $"{rank}|{kind ?? ""}|{UnityEngine.Mathf.RoundToInt(silver)}|{UnityEngine.Mathf.RoundToInt(xp)}";
}
