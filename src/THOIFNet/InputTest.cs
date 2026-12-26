using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using Newtonsoft.Json;
using UnityEngine;

#if THOIFNET_TEST

namespace THOIFNet;

// Inject InputMgr fields/callbacks on the guest; the host must execute normal Update/Shoot.
// No ReallyShoot, emitter or skill method is called by this test.
internal static class InputTest
{
    internal static readonly bool Enabled=Plugin.Isolated && Array.IndexOf(Environment.GetCommandLineArgs(),"--thoifnet-inputtest")>=0;
    // Opt-in sustained-shooting blackout scenario (env gates it, the CLI flag still enables the test).
    internal static readonly bool Stability=Plugin.Isolated && Environment.GetEnvironmentVariable("THOIFNET_STABILITY_INPUT")=="1";
    // Test-only sender gate: while true the guest emits no Input packets at all, so the host's real
    // 300 ms expiry runs against a genuine packet gap instead of a simulated flag.
    internal static bool Blackout;
    private static readonly int[] weapons={103,102,104,118,119,142,171};
    internal static int Rounds=>Stability?1:weapons.Length;
    private static uint epoch;
    private static float began;
    internal static readonly float[] Damage=new float[2];
    private static readonly List<object> results=new List<object>();
    internal static LoadoutSelection Choice(int round)=>new LoadoutSelection(weapons[round],-1,-1);
    internal static void Inject(NetworkSession session)
    {
        if(epoch!=session.Epoch) {epoch=session.Epoch;began=-1;Blackout=false;}
        var input=new GameInput {MouseAim=true,MouseWorld=session.World.BossPosition};
        var held=session.World.Hud.Ready && session.Prediction.Ready;
        if(held && began<0) began=Time.realtimeSinceStartup;
        if(held && Stability)
        {
            // Continuous shooting: the control is never released, so after the first press the guest
            // emits no further shoot edge. Only a real absence of Input packets can interrupt it.
            var elapsed=Time.realtimeSinceStartup-began;input.Shoot=1;
            var suppress=elapsed>=3 && elapsed<4;
            if(suppress!=Blackout)
            {
                Blackout=suppress;
                Plugin.Log.LogInfo("INPUTSTAB guest blackout="+suppress+" t="+elapsed.ToString("F2")+" seq="+session.Inputs.SentEdges);
            }
        }
        else if(held)
        {
            var elapsed=Time.realtimeSinceStartup-began;input.Shoot=elapsed<3 || (elapsed>=4 && elapsed<8)?1:0;
        }
        if(!held) return;
        GameInput.Apply(input);
    }
    private static string TextPath(Transform node) {var path=node.name;while(node.parent!=null) {node=node.parent;path=node.name+"/"+path;}return path;}
    // Host-side proof of what the real receive path did. Nothing here injects input: it only reads
    // the applied held value and the real shot counter for actor 2.
    private static IEnumerator HostStability(NetworkSession session)
    {
        // Host combat readiness, the same gates the weapon rounds use. Prediction is configured on
        // the guest only, so it must not be part of the host's readiness here.
        var readyBy=Time.realtimeSinceStartup+60;
        while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat)
        {
            if(Time.realtimeSinceStartup>readyBy) throw new TimeoutException("INPUTSTAB fixture: host combat never became ready");
            yield return null;
        }
        var hudBy=Time.realtimeSinceStartup+20;
        while(!session.World.Hud.Ready)
        {
            if(Time.realtimeSinceStartup>hudBy) throw new TimeoutException("INPUTSTAB fixture: host HUD never became ready");
            yield return null;
        }
        // The second actor exists only after the host combat gate above.
        var actor=ActorContexts.Actors[1];
        float Held() {using(actor.Enter()) return InputMgr.ShootKeyboard;}
        var started=Time.realtimeSinceStartup;var until=started+12;
        var edgesAtPress=-1;var pressed=false;
        float pressedAt=-1,droppedAt=-1,resumedAt=-1;var shotsAtDrop=0;var heldBefore=false;
        while(Time.realtimeSinceStartup<until)
        {
            using(actor.Enter()) {actor.Player.InvincibleTime=99999;actor.Player.CurLevel=4;}
            var held=Held()>.1f;
            // The initial press is the fixture's baseline, not a transition.
            if(!pressed && held) {pressed=true;pressedAt=Time.realtimeSinceStartup;edgesAtPress=session.AppliedEdges;heldBefore=held;yield return null;continue;}
            if(pressed)
            {
                if(heldBefore && !held && droppedAt<0) {droppedAt=Time.realtimeSinceStartup;shotsAtDrop=ActionDiagnostics.Shots[1];}
                else if(!heldBefore && held)
                {
                    if(droppedAt<0) throw new InvalidOperationException("INPUTSTAB fixture: held shoot was never interrupted, no blackout was observed");
                    resumedAt=Time.realtimeSinceStartup;break;
                }
            }
            heldBefore=held;
            yield return null;
        }
        // Resumption must be a real accepted shot, not just a restored held flag.
        var shotsAtResume=ActionDiagnostics.Shots[1];var shotBy=Time.realtimeSinceStartup+2;
        while(resumedAt>=0 && ActionDiagnostics.Shots[1]==shotsAtResume && Time.realtimeSinceStartup<shotBy) yield return null;
        var shotsAfterResume=ActionDiagnostics.Shots[1]-shotsAtResume;
        var edgesAfterPress=session.AppliedEdges-edgesAtPress;
        // With no resume the control stays dropped through the end of observation, so the gap is a
        // lower bound rather than an exact measurement.
        var droppedForMs=droppedAt<0?-1:((resumedAt>=0?resumedAt:Time.realtimeSinceStartup)-droppedAt)*1000;
        var shotsWhileDropped=ActionDiagnostics.Shots[1]-shotsAtDrop-shotsAfterResume;
        var row=new {GuestRounds=Rounds,Stability,EdgesAfterPress=edgesAfterPress,DroppedForMs=droppedForMs,Resumed=resumedAt>=0,ShotsBeforeDrop=shotsAtDrop,ShotsWhileDropped=shotsWhileDropped,ShotsAfterResume=shotsAfterResume,HostHeld=Held(),Trace=ActionDiagnostics.Report};
        Directory.CreateDirectory(Plugin.SaveDirectory);
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"input-stability.json"),JsonConvert.SerializeObject(row,Formatting.Indented));
        // The guest never releases the control, so any edge after the initial press would be an
        // unwanted one-shot action rather than sustained shooting.
        if(pressedAt<0) throw new InvalidOperationException("INPUTSTAB fixture: the guest's held shoot never reached the host: "+JsonConvert.SerializeObject(row));
        if(edgesAfterPress!=0) throw new InvalidOperationException("INPUTSTAB fixture: sustained hold must not add any edge after the press: "+JsonConvert.SerializeObject(row));
        if(droppedAt<0) throw new InvalidOperationException("INPUTSTAB fixture: the host never observed the held control expire, no blackout reached it: "+JsonConvert.SerializeObject(row));
        if(droppedForMs<=300) throw new InvalidOperationException("INPUTSTAB fixture: observed gap does not exceed the 300 ms expiry: "+JsonConvert.SerializeObject(row));
        if(resumedAt<0)
            throw new InvalidOperationException("INPUTSTAB RESULT RED sustained shooting did not resume after a "+droppedForMs.ToString("F0")+" ms blackout with no new edge: "+JsonConvert.SerializeObject(row));
        if(shotsAfterResume<=0)
            throw new InvalidOperationException("INPUTSTAB RESULT RED held shoot was restored after a "+droppedForMs.ToString("F0")+" ms blackout but no new shot was accepted: "+JsonConvert.SerializeObject(row));
        Plugin.Log.LogInfo("INPUTSTAB RESULT GREEN sustained shooting resumed after a "+droppedForMs.ToString("F0")+" ms blackout without a new edge, shots lost="+shotsWhileDropped+" accepted="+shotsAfterResume+" "+JsonConvert.SerializeObject(row));
        // Let the real battle keep running before completing, so the legacy Mode Input snapshot
        // counter can pass its own threshold: GREEN was reached in the 709 ms it took to observe the
        // blackout, which left only 129 snapshots against a >220 expectation. This only extends the
        // observation window; every PASS criterion above is unchanged and has already been asserted.
        yield return new WaitForSecondsRealtime(5f);
        // The existing Mode Input completion marker, reached only after GREEN and every fixture
        // assertion above has passed.
        Plugin.Log.LogInfo("INPUTTEST COMPLETE one weapon blackout scenario");
        CoopSession.Complete(false);yield return new WaitForSecondsRealtime(.5f);
        Plugin.Log.LogInfo("INPUTSTAB COMPLETE");
    }
    internal static IEnumerator Host(NetworkSession session)
    {
        if(Stability) {yield return HostStability(session);yield break;}
        for(var round=0;round<Rounds;round++)
        {
            if(round>0)
            {
                session.InBattle=false;session.Lobby.SetLocal(Choice(round));session.Lobby.ToggleReady();
                while(!session.Lobby.BothReady) yield return null;
                session.Begin();
            }
            while(CoopSession.Starting || !session.RemoteReady || ActorContexts.Actors.Count!=2 || !ActorContexts.Actors[1].Ready || Boss.Instance==null || !Boss.Instance.InCombat) yield return null;
            if(session.Lobby.Choices[0].Weapon!=weapons[round] || session.Lobby.Choices[1].Weapon!=weapons[round])
                throw new InvalidOperationException($"INPUTTEST round {round+1} expected both weapons to be {weapons[round]}");
            if(round==0)
            {
                var texts=Resources.FindObjectsOfTypeAll<UnityEngine.UI.Text>().Select(t=>new {t.name,t.text,t.enabled,t.gameObject.activeInHierarchy,Color=t.color.ToString(),Path=TextPath(t.transform)}).ToArray();
                File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"native-ui-texts.json"),JsonConvert.SerializeObject(texts,Formatting.Indented));
            }
            Array.Clear(Damage,0,Damage.Length);var shot1=ActionDiagnostics.Shots[0];var shot2=ActionDiagnostics.Shots[1];
            var until=Time.realtimeSinceStartup+7;
            while(Time.realtimeSinceStartup<until)
            {
                foreach(var actor in ActorContexts.Actors) using(actor.Enter()) {actor.Player.InvincibleTime=99999;actor.Player.CurLevel=4;}
                var primary=ActorContexts.Actors[0];
                using(primary.Enter()) GameInput.Apply(new GameInput {MouseAim=false,Shoot=1,Aim=((Vector2)(Boss.Instance.transform.position-primary.Player.transform.position)).normalized});
                yield return null;
            }
            using(ActorContexts.Actors[0].Enter()) GameInput.Apply(default);
            yield return new WaitForSecondsRealtime(2);
            var p1=ActionDiagnostics.Shots[0]-shot1;var p2=ActionDiagnostics.Shots[1]-shot2;
            var row=new {Round=round+1,Weapon=weapons[round],HostFocused=Application.isFocused,ShotsP1=p1,ShotsP2=p2,DamageP1=Damage[0],DamageP2=Damage[1],Trace=ActionDiagnostics.Report};
            results.Add(row);File.WriteAllText(Path.Combine(Plugin.SaveDirectory,"input-validation.json"),JsonConvert.SerializeObject(results,Formatting.Indented));
            if(p1==0 || p2==0 || Damage[0]<=0 || Damage[1]<=0) throw new InvalidOperationException("INPUTTEST weapon did not fire/hit through the normal input path: "+JsonConvert.SerializeObject(row));
            Plugin.Log.LogInfo("INPUTTEST PASS weapon="+weapons[round]+" shots="+p1+"/"+p2+" damage="+Damage[0]+"/"+Damage[1]+" focused="+Application.isFocused);
            ScreenCapture.CaptureScreenshot(Path.Combine(Plugin.SaveDirectory,"input-"+weapons[round]+".png"));
            CoopSession.Complete(false);yield return new WaitForSecondsRealtime(.5f);
        }
        Plugin.Log.LogInfo("INPUTTEST COMPLETE rounds="+Rounds);
    }
}
[HarmonyPatch(typeof(Boss),"set_CurHP")]
internal static class InputDamageTrace
{
    private static void Prefix(Boss __instance,out float __state)=>__state=__instance.CurHP;
    private static void Postfix(Boss __instance,float __state)
    {
        if(!InputTest.Enabled || !CoopSession.Host || !CoopSession.Active || ActorContexts.Current==null) return;
        var damage=__state-__instance.CurHP;if(damage>0) InputTest.Damage[ActorContexts.Current.Id-1]+=damage;
    }
}

// Automated instances replay InputMgr callbacks; desktop typing must not add extra presses.
[HarmonyPatch(typeof(InputMgr),"Event",new[]{typeof(UnityEngine.InputSystem.InputAction.CallbackContext)})]
internal static class IsolatedDeviceInput
{
    private static readonly bool Replaying=Plugin.Isolated &&
        Environment.GetEnvironmentVariable("THOIFNET_DEMO_PLAY")!="1" &&
        Environment.GetEnvironmentVariable("THOIFNET_MOVEMENT_MANUAL")!="1" &&
        (Environment.GetCommandLineArgs().Contains("--thoifnet-hosttest") || Environment.GetCommandLineArgs().Contains("--thoifnet-clienttest"));
    private static bool Prefix()=>(!Replaying || HeroInteractionTest.CheckingElevator) &&
        (!RoundPresentation.Blocked || CoopSession.Starting);
}
#endif
