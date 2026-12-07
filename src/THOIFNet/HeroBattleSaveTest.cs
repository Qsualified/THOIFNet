using System;
using System.Collections;
using System.Linq;
using HarmonyLib;
using UnityEngine;

namespace THOIFNet;

internal static class HeroBattleSaveTest
{
    private static string? Mode => HeroCampTest.Enabled && Environment.GetEnvironmentVariable("THOIFNET_CAMP_STOP")=="EndBattleCut"
        ? Environment.GetEnvironmentVariable("THOIFNET_BATTLE_SAVE_AUDIT") : null;
    internal static bool Enabled => Mode is "before" or "after";
    private static bool measuring;
    private static int writes;

    [HarmonyPatch(typeof(DataMgr),nameof(DataMgr.NextLevel))]
    private static class MatchFirstBattle
    {
        private static void Prefix()
        {
            if(Enabled && CoopSession.Host && CoopSession.Hero is {Level:-1} run && run.Shared.Out.Count==0)
                UnityEngine.Random.InitState(6243);
        }
    }

    [HarmonyPatch(typeof(HeroPairStore),"Write")]
    private static class SlowDisk
    {
        private static void Prefix()
        {
            if (!measuring) return;
            writes++;
            System.Threading.Thread.Sleep(100);
        }
    }

    [HarmonyPatch(typeof(HeroCamp),nameof(HeroCamp.Tick))]
    private static class PreviousBattleCheckpoint
    {
        private static void Prefix(HeroCamp __instance,NetworkSession room)
        {
            if (measuring && room.Host && Mode=="before" && __instance.Phase==CampPhase.Fighting)
                HeroCampTest.Check(room.CaptureHero(CoopSession.Hero!),"previous battle checkpoint");
        }
    }

    internal static IEnumerator SampleCamp(NetworkSession room,HeroRun run)
    {
        if(room.Host)
        {
            HeroCampTest.Mark("camp-ui-uncovered");
        }
        else
        {
            yield return HeroCampTest.Wait("camp UI clear on host",()=>HeroCampTest.Seen("camp-ui-uncovered"));
        }
        yield return HeroCampTest.Wait("actors",()=>!DynamicPanel.Instance.ExistTC &&
            !DynamicPanel.Instance.ExistTeaching && !DynamicPanel.Instance.ExistFrame && !DialogueMgr.Instance.isActiveAndEnabled);
        var samples=new float[240];
        for(int i=0;i<samples.Length;i++)
        {
            yield return null;
            samples[i]=Time.unscaledDeltaTime*1000f;
        }
        Array.Sort(samples);
        var start=Time.realtimeSinceStartupAsDouble;
        int frame=Time.frameCount;
        run.Trade.Request(TradeOp.Bag);
        yield return HeroCampTest.Wait("bag first active frame",()=>EquipPanel.Instance.gameObject.activeInHierarchy);
        Plugin.Log.LogInfo($"S8 camp mode={Mode} role={(room.Host?"host":"guest")} size={Screen.width}x{Screen.height} frames={samples.Length} p95={samples[227]:F2} p99={samples[237]:F2} bagActiveMs={(Time.realtimeSinceStartupAsDouble-start)*1000:F2} bagFrames={Time.frameCount-frame} bagAwaiting={run.Trade.Awaiting} ping={room.Ping}");
        yield return HeroCampTest.Wait("bag interactive",()=>!EquipPanel.Instance.CantOprate && !run.Trade.Awaiting);
        run.Trade.Request(TradeOp.Close);
        yield return HeroCampTest.Wait("bag closed",()=>!EquipPanel.Instance.gameObject.activeInHierarchy && !run.Trade.Awaiting);
        HeroCampTest.Mark("camp-measured-"+room.Host);
        yield return HeroCampTest.Wait("both camps sampled",()=>HeroCampTest.Seen("camp-measured-"+!room.Host));
    }

    internal static IEnumerator Sample(NetworkSession room,HeroRun run)
    {
        var hud=room.World.Hud;
        if(room.Host)
            foreach(var actor in ActorContexts.Actors)
                actor.Player.InvincibleTime=20;
        HeroCampTest.Mark("slow-disk-ready-"+room.Host);
        yield return HeroCampTest.Wait("matching battle sample",()=>HeroCampTest.Seen("slow-disk-ready-"+!room.Host));
        measuring=true;
        var samples=new float[240];
        long firstInput=room.Host?room.AppliedInputSequence:room.World.ReceivedSnapshots;
        for(int frame=0;frame<samples.Length;frame++)
        {
            var input=new GameInput{MoveStick=new Vector2(frame%60<30?1:-1,0),MouseAim=true};
            if(room.Host)
            {
                using var scope=ActorContexts.Actors[0].Enter();
                GameInput.Apply(input);
                if(frame%24==0) HoreModeSettings.Instance.CoinInner+=1;
            }
            else HeroCampTest.Input=input;
            yield return null;
            samples[frame]=Time.unscaledDeltaTime*1000f;
        }
        measuring=false;
        HeroCampTest.Input=default;
        Array.Sort(samples);
        long progress=(room.Host?room.AppliedInputSequence:room.World.ReceivedSnapshots)-firstInput;
        Plugin.Log.LogInfo($"S8 slow disk mode={Mode} role={(room.Host?"host":"guest")} level={run.Level} size={Screen.width}x{Screen.height} frames={samples.Length} injectedWriteMs=100 writes={writes} p95={samples[227]:F2} p99={samples[237]:F2} max={samples.Last():F2} progress={progress}");
        if(room.Host) HeroCampTest.Check(writes==(Mode=="before"?10:0),"battle write count "+Mode);
        HeroCampTest.Check(hud.Ready && run.Camp.Phase==CampPhase.Fighting,"same attempt throughout slow disk sample");
        HeroCampTest.Mark("slow-disk-done-"+room.Host);
        yield return HeroCampTest.Wait("both slow disk samples",()=>HeroCampTest.Seen("slow-disk-done-"+!room.Host));
    }
}
