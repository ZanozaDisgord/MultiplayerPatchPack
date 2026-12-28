using Verse;
using RimworldMultiplayer.Api;
using UnityEngine;

namespace IsekaiDungeonsMultiplayer;

public sealed class DungeonSession : GameComponent
{
    public DungeonSession(Game game) { Movement.ResetExitRequests(); }

    public override void GameComponentOnGUI()
    {
        Movement.GuestExitKey();
        Travel.RecoverLostMap();
        TowerParty.Draw();
        TowerMove.OnGUI();
    }

    public override void FinalizeInit()
    {
        PocketRepair.AfterLoad();
        RanchPrune.Prune();
    }

    public override void GameComponentTick()
    {
        RanchPrune.PruneIfChanged();
        Treasure.TickHost();
    }

    sealed class MoveCheck(Pawn pawn, Map map, IntVec3 target, bool manual)
    {
        internal readonly Pawn Pawn = pawn;
        internal readonly Map Floor = map;
        internal readonly IntVec3 Start = pawn.Position;
        internal readonly IntVec3 Target = target;
        internal readonly bool Manual = manual;
        internal float Deadline = Time.realtimeSinceStartup + 4f;
        internal int FloorTicks;
        internal int WorldStart = Find.TickManager.TicksGame;
        internal bool Waiting = manual;
    }

    readonly Dictionary<int, MoveCheck> checks = new();

    internal void WatchMove(int slot, Pawn pawn, Map map, IntVec3 target, bool manual)
    {
        checks[slot] = new MoveCheck(pawn, map, target, manual);
    }

    internal void FloorTick(Map map)
    {
        // ExecuteOnFloor can drop a check, so walk a snapshot of the slots.
        foreach (int slot in checks.Keys.ToArray())
        {
            if (!checks.TryGetValue(slot, out var check) || check.Floor != map) continue;
            check.FloorTicks++;
            if (!check.Waiting) continue;
            check.Waiting = false;
            if (Time.realtimeSinceStartup >= check.Deadline)
            {
                checks.Remove(slot);
                TowerMove.Reply(slot, "Этаж начал обновляться слишком поздно. Повтори приказ.");
                continue;
            }
            TowerMove.ExecuteOnFloor(slot, check.Pawn, map, check.Target);
        }
    }

    internal void CancelCheck(int slot) => checks.Remove(slot);

    long nextPocketRepair;

    // Poll in real time so a stopped map clock cannot suppress its own diagnostic.
    public override void GameComponentUpdate()
    {
        Travel.TickPendingJump();
        if (Current.ProgramState == ProgramState.Playing && Scribe.mode == LoadSaveMode.Inactive &&
            Find.World?.worldObjects != null && Environment.TickCount64 >= nextPocketRepair)
        {
            nextPocketRepair = Environment.TickCount64 + 250;
            PocketRepair.RepairLive();
        }
        if (checks.Count == 0) return;
        if (!Multiplayer.InSession || !Multiplayer.IsHost)
        {
            checks.Clear();
            return;
        }
        foreach (int slot in checks.Keys.ToArray())
        {
            if (!checks.TryGetValue(slot, out var check)) continue;
            var pawn = check.Pawn;
            if (!pawn.Spawned || pawn.Map != check.Floor || pawn.Position != check.Start)
            {
                checks.Remove(slot);
                continue;
            }
            if (Time.realtimeSinceStartup < check.Deadline) continue;
            checks.Remove(slot);
            int elapsed = Find.TickManager.TicksGame - check.WorldStart;
            string report = $"Тики этажа за 4 с — {check.FloorTicks}, игра — {elapsed}, пауза — {Find.TickManager.Paused}. " +
                $"Задание — {pawn.CurJobDef?.defName ?? "нет"}, путь — {pawn.pather?.Moving}.";
            Log.Warning(Bind.Log + $"Tower v10 map={check.Floor.uniqueID} pawn={pawn.thingIDNumber} " + report);
            if (check.Manual || !Find.TickManager.Paused)
                TowerMove.Reply(slot, report);
        }
    }
}
