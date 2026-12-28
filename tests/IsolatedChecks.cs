#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using LiteNetLib.Utils;
using THOIFNet;
using DropOutcome = THOIFNet.MovementPilotTest.DropOutcome;
using ShapeFrame = THOIFNet.MovementPilotTest.ShapeFrame;
using DropRecord = THOIFNet.MovementPilotTest.DropRecord;
using Cue = THOIFNet.ArenaDualTest.Cue;

internal static class IsolatedChecks
{
    internal static void Run(Action<bool,string> check, Action<Action,string> reject)
    {
        CheckPackets(check, reject);
        CheckShapes(check, reject);
        CheckPickups(check, reject);
        CheckHeroScenarios(check);
        CheckSettlements(check);
        CheckDriver(check);
        MotionChecks.Replay(check, reject);
    }

    private static void CheckPackets(Action<bool,string> check, Action<Action,string> reject)
    {
        var writer = new NetDataWriter();
        foreach (var kind in Enum.GetValues<DerivedEventKind>())
        {
            writer.Reset();
            var packet = new DerivedPacket(7,kind,21,84,2,3,-1,2,3.5f,4);
            DerivedCodec.Write(writer,packet);
            var reader = new NetDataReader(writer.CopyData());
            check(writer.Length == DerivedCodec.PacketSize && DerivedCodec.TryRead(reader,out var actual) &&
                actual.Equals(packet) && reader.AvailableBytes == 0, "derived projectile " + kind);
        }
        var bytes = writer.CopyData();
        foreach (var invalid in new[] { bytes[..^1], bytes.Append((byte)0).ToArray() })
            check(!DerivedCodec.TryRead(new NetDataReader(invalid),out _), "derived packet exact length");
        foreach (var kind in new byte[] { 0, 12, 255 })
        {
            bytes[4] = kind;
            check(!DerivedCodec.TryRead(new NetDataReader(bytes),out _), "invalid derived event " + kind);
        }
        for (int field = 0; field < 4; field++)
        {
            var invalid = writer.CopyData();
            BitConverter.GetBytes(field % 2 == 0 ? float.NaN : float.NegativeInfinity).CopyTo(invalid,15 + 4 * field);
            check(!DerivedCodec.TryRead(new NetDataReader(invalid),out _), "non-finite projectile field " + field);
        }

        foreach (int amount in new[] { -1, 0, 1, 100, 101 })
        {
            writer.Reset();
            writer.Put(8u); writer.Put(3u); writer.Put(55u);
            writer.Put(2); writer.Put(700); writer.Put(amount);
            bool valid = ClownpiecePatternTest.TryReadProxyHit(new NetDataReader(writer.CopyData()),out var hit);
            check(valid == (amount is >= 1 and <= 100) &&
                (!valid || hit.Equals(new ClownpiecePatternTest.ProxyHitPacket(8,3,55,2,700,amount))),
                "proxy hit amount " + amount);
        }

        NetDataReader Signal(Cue cue)
        {
            writer.Reset();
            writer.Put(6u);
            writer.Put((byte)cue);
            return new NetDataReader(writer.CopyData());
        }
        Cue previous = 0;
        foreach (var cue in Enum.GetValues<Cue>())
        {
            bool host = cue is not (Cue.Fire or Cue.ClipFire);
            check(ArenaDualTest.ReadCue(Signal(cue),6,host,previous) == cue, "Boss cue " + cue);
            reject(() => ArenaDualTest.ReadCue(Signal(cue),5,host,previous), "stale Boss cue");
            reject(() => ArenaDualTest.ReadCue(Signal(cue),6,!host,previous), "wrong Boss cue sender");
            reject(() => ArenaDualTest.ReadCue(Signal(cue),6,host,cue), "duplicate Boss cue");
            previous = cue;
        }
        reject(() => ArenaDualTest.ReadCue(Signal((Cue)255),6,true,previous), "unknown Boss cue");

        bool Positions(uint epoch, uint? previousTick, float x)
        {
            writer.Reset();
            writer.Put(2u); writer.Put(0u);
            foreach (float f in new[] { x,2,3,4,5,6 }) writer.Put(f);
            return HudPositionTest.TryReadPositions(new NetDataReader(writer.CopyData()),epoch,previousTick,
                out uint tick,out var first,out var second) && tick == 0 && first == (x,2,3) && second == (4,5,6);
        }
        check(Positions(2,null,1) && Positions(2,uint.MaxValue,1), "HUD initial and wrapped tick");
        check(!Positions(1,null,1) && !Positions(2,0,1) && !Positions(2,1,1), "HUD stale epoch, duplicate or late tick");
        reject(() => Positions(2,null,float.NaN), "non-finite HUD coordinate");
    }

    private static void CheckShapes(Action<bool,string> check, Action<Action,string> reject)
    {
        byte[] Sample(int index, int step, byte kind)
        {
            var writer = new NetDataWriter();
            writer.Put(index);
            writer.Put(step);
            writer.Put(kind);
            for (int i = 0; i < 13; i++) writer.Put(i + 0.25f);
            return writer.CopyData();
        }
        ShapeFrame Read(byte[] bytes, bool blade = false) => new(new NetDataReader(bytes), blade);
        for (byte kind = 1; kind <= 4; kind++)
        {
            var frame = Read(Sample(kind,18,kind), blade:kind <= 2);
            frame.CheckOrder(kind,17,kind);
            check(frame.Index == kind && frame.Kind == kind && frame.Angle == 2.25f &&
                frame.Position == (.25f,1.25f) && frame.Center == (9.25f,10.25f) && frame.Size == (11.25f,12.25f),
                "collider shape " + kind);
        }
        var valid = Sample(2,10,2);
        reject(() => Read(valid[..^1]), "short collider");
        reject(() => Read(valid.Append((byte)0).ToArray()), "trailing collider data");
        reject(() => Read(Sample(1,10,2),true), "wrong blade type");
        reject(() => Read(Sample(0,10,1)), "zero shape index");
        reject(() => Read(Sample(1,10,5)), "unknown collider");
        reject(() => Read(valid).CheckOrder(0,0,0), "missing first collider");
        reject(() => Read(valid).CheckOrder(2,8,2), "late collider step");
        reject(() => Read(valid).CheckOrder(2,9,1), "type changed during capture");
        BitConverter.GetBytes(float.PositiveInfinity).CopyTo(valid,valid.Length - 4);
        reject(() => Read(valid), "invalid final dimension");
    }

    private static void CheckPickups(Action<bool,string> check, Action<Action,string> reject)
    {
        foreach (int first in new[] {1, 2})
        {
            var unique = new DropRecord(1);
            int other = 3 - first;
            check(unique.Claim(first, true, true) == DropOutcome.DenyIneligible && unique.ClaimedMask == 0 &&
                unique.Claim(first, true, false) == DropOutcome.Grant && unique.Winner == first &&
                unique.Claim(other, false, false) == DropOutcome.DenyAlreadyClaimed,
                "full inventory preserves unique reward, first valid claim wins P" + first);
            var shared = new DropRecord(4);
            check(shared.Claim(first, true, false) == DropOutcome.Grant &&
                shared.Claim(first, true, false) == DropOutcome.DenyAlreadyClaimed &&
                shared.Claim(other, true, false) == DropOutcome.Grant && shared.ClaimedMask == 3 && shared.Winner == 0,
                "one reward per player, P" + first + " first");
        }
        var personal = new DropRecord(5);
        reject(() => personal.Claim(3,true,false), "invalid pickup owner");
        check(personal.Claim(1,true,false) == DropOutcome.DenyNotOwner &&
            personal.Claim(2,false,false) == DropOutcome.DenyRetired && personal.ClaimedMask == 0 &&
            personal.Claim(2,true,false) == DropOutcome.Grant, "personal pickup requires owner and a live reward");

        int Next(int previous, params byte[] bytes) =>
            MovementPilotTest.ReadBarrier(new NetDataReader(bytes), previous, 7, "offline");
        check(Next(0,1) == 1 && Next(6,7) == 7, "first and final synchronization steps");
        foreach (byte invalid in new byte[] {0,1,3}) reject(() => Next(1,invalid), "out-of-order synchronization");
        reject(() => Next(7,8), "signal after final synchronization");
        reject(() => Next(0), "missing synchronization byte");
        reject(() => Next(0,1,2), "extra synchronization byte");
    }

    private static void CheckHeroScenarios(Action<bool,string> check)
    {
        var native = HeroEvidence.Native;
        var table = native.RouteGate;
        var used = new HashSet<int>();
        foreach (string line in native.HeroRoutes.Single(r => r.Variant == "Six").Events)
        {
            var match = Regex.Match(line, @"^S7 controlled encounter row=(\d+) type=(\d+) task=(\d+)");
            if (!match.Success) continue;
            int row = HeroScenarioTest.NextEncounter(int.Parse(match.Groups[3].Value),table.ExcludedTasks,used);
            check(row == int.Parse(match.Groups[1].Value) && table.Types[row] == int.Parse(match.Groups[2].Value)
                && used.Add(row), "native encounter order " + line);
        }
        check(used.Count == 6 && HeroScenarioTest.NextEncounter(10000,table.ExcludedTasks,used) == -1,
            "no seventh event or recycled draw");
        check(HeroScenarioTest.NextEncounter(10003,table.ExcludedTasks,new HashSet<int>{0,3,4}) == -1,
            "skip the draw when every remaining event is excluded");

        foreach (bool isHeat in new[] { false, true })
        {
            var rows = isHeat ? native.Catalog.Heat : native.Catalog.Aromas;
            var expected = isHeat ? Enumerable.Range(0,16) : Enumerable.Range(1,20);
            bool Complete(int[] passed, int[] empty, int skipped = 0) =>
                HeroScenarioTest.CatalogComplete(isHeat,expected,passed,empty,skipped);
            check(Complete(rows.Passed,rows.Empty,rows.Skipped.Length), "recorded effect catalog, heat=" + isHeat);
            check(!Complete(rows.Passed[1..],rows.Empty) && !Complete(rows.Passed.Append(1).ToArray(),rows.Empty) &&
                !Complete(rows.Passed,rows.Empty,1) && !Complete(rows.Passed[1..],rows.Empty.Append(1).ToArray()),
                "missing, duplicate, skipped or empty active effect, heat=" + isHeat);
        }

        var sets = native.EffectSets.OrderBy(s => s.Set).ToArray();
        var aromas = sets.SelectMany(s => s.Aromas).Select(a => a.Id).Distinct().ToArray();
        var heat = sets.Select(s => s.Heat).Distinct().ToArray();
        var curses = sets.Select(s => s.Curse).Distinct().ToArray();
        check(sets.Length == 4 && aromas.Length == 7, "native effect ownership samples");
        foreach (var sample in sets)
        {
            var plan = new HeroScenarioTest.EffectSet(sample.Set,heat.Length,curses.Length,aromas.Length);
            check(plan.ContractOwner == sample.ContractOwner && heat[plan.HeatIndex] == sample.Heat &&
                curses[plan.CurseIndex] == sample.Curse && plan.Count == sample.Aromas.Length,
                "contract, curse and heat set " + sample.Set);
            var slots = new HashSet<(int,int)>();
            for (int i = 0; i < plan.Count; i++)
            {
                var (owner,slot,index) = plan.Aroma(i);
                check(sample.Aromas[i] == new RecordedAroma(owner,aromas[index]) && slot < 3 && slots.Add((owner,slot)),
                    $"aroma owner and slot set={sample.Set} index={i}");
            }
        }
        var small = new HeroScenarioTest.EffectSet(int.MaxValue,1,1,3);
        check(small.Count == 3 && small.Aroma(2).Choice == 2, "small pool and large set index");
    }

    private static void CheckSettlements(Action<bool,string> check)
    {
        // W = clear, D = wipe, - = no result after a lost acknowledgement or missing trace.
        foreach (var (mode,outcomes) in new[] { ("deadline","WWWD"), ("items","WW-"), ("repeat","DW-"),
            ("free","WW--"), ("trace","--D") })
        for (int i = 0; i < outcomes.Length; i++)
        {
            var result = SuikaSettlementTest.Expected("output-"+mode,(uint)i+1);
            var expected = outcomes[i] switch { 'W' => SuikaResult.Victory, 'D' => SuikaResult.Defeat, _ => SuikaResult.Aborted };
            check(result == expected, $"Suika {mode} round {i+1}");
        }
        foreach (var result in Enum.GetValues<SuikaResult>())
        foreach (bool host in new[] { true,false })
        {
            bool won = result == SuikaResult.Victory, aborted = result == SuikaResult.Aborted;
            int stages = host && won ? 1 : 0;
            SuikaSettlementTest.Check(result,host,aborted,!aborted,won,stages,stages);
            void Reject(bool finished,bool reward,int ends,int clears)
            {
                try { SuikaSettlementTest.Check(result,host,aborted,finished,reward,ends,clears); }
                catch (InvalidOperationException) { return; }
                throw new Exception($"Accepted inconsistent Suika settlement {result} host={host}");
            }
            Reject(aborted,won,stages,stages);
            Reject(!aborted,!won,stages,stages);
            Reject(!aborted,won,stages+1,stages);
            Reject(!aborted,won,stages,stages+1);
        }
    }

    private static void CheckDriver(Action<bool,string> check)
    {
        var cleanup = new List<string>();
        IEnumerator Child()
        {
            try
            {
                yield return null;
                throw new InvalidOperationException("child");
            }
            finally { cleanup.Add("child"); }
        }
        IEnumerator Parent(IEnumerator child)
        {
            try { yield return child; }
            finally { cleanup.Add("parent"); }
        }
        Exception failure = null;
        int ticks = 0;
        var run = TrialDriverTest.Run(Parent(Child()),() => ticks++,error => failure = error,propagate:false);
        check(run.Count() == 1 && failure?.Message == "child" && ticks == 3 &&
            cleanup.SequenceEqual(new[] {"child","parent"}), "child failure surfaces and releases in reverse order");

        cleanup.Clear();
        using (var steps = TrialDriverTest.Run(Parent(Child()),() => {},e => failure = e).GetEnumerator())
            check(steps.MoveNext(), "start nested trial");
        check(cleanup.SequenceEqual(new[] {"child","parent"}), "cancellation releases both iterators");

        var engineWait = Child();
        check(ReferenceEquals(engineWait,TrialDriverTest.Run(Parent(engineWait),() => {},e => failure = e,
            yieldToEngine:child => child == engineWait).Single()), "let Unity handle its own wait instructions");
        double now = 0;
        var wait = TrialDriverTest.Wait(() => false,2,() => now,() => "test deadline");
        check(wait.MoveNext(), "trial yields while waiting");
        now = 2;
        failure = null;
        bool propagated = false;
        try { TrialDriverTest.Run(wait,() => {},e => failure = e).ToList(); }
        catch (TimeoutException e) when (ReferenceEquals(e,failure)) { propagated = true; }
        check(propagated, "driver reports and propagates the timeout at its deadline");
        var failed = TrialDriverTest.Wait(() => true,1,() => now,() => "trial",() => "lost room");
        TrialDriverTest.Run(failed,() => {},e => failure = e,propagate:false).ToList();
        check(failure is InvalidOperationException && failure.Message.Contains("lost room"), "failure precedes readiness");
    }
}
#endif
