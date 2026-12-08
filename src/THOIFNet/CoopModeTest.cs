#if THOIFNET_TEST
using System;
using HarmonyLib;

namespace THOIFNet;

internal static class CoopModeTest
{
    internal static void Run()
    {
        var setMode = (Action<CoopMode>)AccessTools.PropertySetter(typeof(CoopSession),nameof(CoopSession.Mode))
            .CreateDelegate(typeof(Action<CoopMode>));
        var allowNativeLoad = (Func<bool>)AccessTools.Method(typeof(HeroLoadGuard),"Prefix").CreateDelegate(typeof(Func<bool>));
        Check(CoopSession.Mode==CoopMode.None && CoopSession.Hero==null,"initial state");
        var run = new HeroRun();
        CoopSession.Hero = run;
        try
        {
            foreach (var mode in new[] { CoopMode.BossLobby, CoopMode.BossBattle })
            {
                setMode(mode);
                foreach (var suspended in new[] { false, true })
                {
                    run.Suspended = suspended;
                    Check(CoopSession.InBossFlow && !CoopSession.InHeroFlow && CoopSession.Hero==run &&
                        CoopSession.HeroInFlow==null && allowNativeLoad(),
                        mode+" skips Hero input and the Hero load patch with a retained run");
                    Check(CoopSession.HeroBlocksInput(2)==(mode==CoopMode.BossLobby && suspended),
                        mode+" only blocks Hero input for a suspended camp overlay");
                    Reject(() => run.Camp.Tick(null!),mode+" rejects a direct Hero update");
                }
            }
            setMode(CoopMode.Hero);
            Check(CoopSession.InHeroFlow && !CoopSession.InBossFlow,"Hero mode classification");
            Reject(() => allowNativeLoad(),"suspended Hero load patch");
            Reject(() => run.Camp.Tick(null!),"suspended Hero update");
            run.Suspended = false;
            Check(CoopSession.HeroInFlow==run && !allowNativeLoad(),"running Hero owns the load patch");
        }
        finally
        {
            CoopSession.Hero = null;
            setMode(CoopMode.None);
        }
        Plugin.Log.LogInfo("COOP MODE TEST PASS");
    }

    private static void Check(bool condition,string scenario)
    {
        if (!condition) throw new InvalidOperationException("COOP MODE TEST failed: "+scenario);
    }

    private static void Reject(Action action,string scenario)
    {
        try { action(); }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Hero gameplay executed",StringComparison.Ordinal)) { return; }
        throw new InvalidOperationException("COOP MODE TEST accepted: "+scenario);
    }
}
#endif
