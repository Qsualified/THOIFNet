using System;
using System.Collections;
using System.IO;
using System.Linq;
using HarmonyLib;
using Spine.Unity;
using UnityEngine;
using static THOIFNet.HeroCampTest;
using static THOIFNet.HeroPhase6ObsTest;

namespace THOIFNet;

// Invoke the real main-menu button. A direct BeginHero skips the inactive
// menu that was leaving its own audio source alive under the guest's music.
internal static class HeroCampPresentationTest
{
    internal static bool Enabled => Plugin.Isolated && Plugin.LoopbackTest &&
        Environment.GetEnvironmentVariable("THOIFNET_CAMP_PRESENTATION") == "1";

    internal static IEnumerator Open(bool host)
    {
        PlayerMarkers.OutlineEnabled = PlayerMarkers.Tint = true;
        PlayerMarkers.ColorIndex = host ? 2 : 0;
        yield return CoopLobbyTest.Open(MainMenuPanel.Instance);
        Audio("lobby");
    }

    private static void Audio(string step)
    {
        foreach (var source in UnityEngine.Object.FindObjectsByType<AudioSource>(FindObjectsSortMode.None))
        {
            if (!source.clip || !source.isPlaying || source.clip.length < 6 && !source.loop) continue;
            Record("campAudio", new { step, id = source.GetInstanceID(), clip = source.clip.name, source.name,
                root = source.transform.root.name, source.timeSamples, source.volume, source.mute, source.loop });
        }
        Record("campListener", new { step, AudioListener.volume });
    }

    private static SkeletonAnimation[] Rigs =>
        (SkeletonAnimation[])AccessTools.Field(typeof(PlayerMarkers), "rigs").GetValue(null);

    private static void View(string step, CoopActor actor)
    {
        var player = actor.Player;
        foreach (var shop in UnityEngine.Object.FindObjectsByType<Rabi.InteractableObject>(FindObjectsSortMode.None)
                     .Where(s => (int)s.enumInteractableObject == 3000))
        {
            var socket = shop.GetInteractStateSocket();
            var icon = socket ? socket!.GetComponent<SpriteRenderer>() : null;
            Record("campShop", new { step, shop.StateIcon, sprite = icon && icon!.sprite ? icon.sprite.name : null,
                visible = icon && icon!.enabled && icon.gameObject.activeInHierarchy, shop.name });
        }
        var rigs = Rigs;
        var kasa = player.MonsterKasa ? player.MonsterKasa.GetComponentInChildren<YGS>(true) : null;
        var umbrellaMesh = kasa && kasa!.Anim ? kasa.Anim.GetComponent<MeshRenderer>() : null;
        var active = UnityEngine.Object.FindObjectsByType<SkeletonAnimation>(FindObjectsSortMode.None)
            .Where(r => rigs.Any(p => p && p.skeletonDataAsset == r.skeletonDataAsset) &&
                r.GetComponent<Renderer>() is { enabled:true } render && !render.forceRenderingOff)
            .Select(r => new { r.name, x = r.transform.position.x, id = Array.IndexOf(rigs, r) + 1 }).ToArray();
        Record("campActors", new { step, active, p2 = HeroDualCamp.Visible, actor.Id,
            x = player.transform.position.x, player.Kasa, umbrella = player.MonsterKasa && player.MonsterKasa.activeInHierarchy,
            canopy = umbrellaMesh && umbrellaMesh!.enabled && umbrellaMesh.gameObject.activeInHierarchy,
            ghost = player.SprintGhost && player.SprintGhost.isActiveAndEnabled,
            weapon = actor.Data.CurEquipSpellCards.Count > 2 ? actor.Data.CurEquipSpellCards[2].ID : -1,
            player.GDFJ, gdfj = player.GDFJGo && player.GDFJGo.activeInHierarchy });
    }

    internal static void Preview(string step)
    {
        var frame = ScreenCapture.CaptureScreenshotAsTexture();
        var previous = RenderTexture.active;
        var target = RenderTexture.GetTemporary(640, 360);
        var small = new Texture2D(640, 360, TextureFormat.RGB24, false);
        try
        {
            Graphics.Blit(frame, target);
            RenderTexture.active = target;
            small.ReadPixels(new Rect(0, 0, 640, 360), 0, 0);
            small.Apply();
            File.WriteAllBytes(Path.Combine(Plugin.SaveDirectory, "camp-" + step + ".jpg"), small.EncodeToJPG(86));
        }
        finally
        {
            RenderTexture.active = previous;
            RenderTexture.ReleaseTemporary(target);
            UnityEngine.Object.Destroy(frame);
            UnityEngine.Object.Destroy(small);
        }
    }

    // Only retain aggregates. Measure at the end of a drawn frame so Update
    // and FixedUpdate running at different frequencies cannot skew the result.
    private static IEnumerator Walk(NetworkSession room, CoopActor actor, int direction, string step)
    {
        Mark(step + room.Host);
        yield return Wait("paired walk " + step, () => Seen(step + !room.Host), 25);
        var end = new WaitForEndOfFrame();
        var player = actor.Player;
        var camera = Camera.main;
        float start = player.transform.position.x, last = CoopCamera.RenderPosition(player).x;
        float offset = last - camera.transform.position.x;
        float maxBack = 0, maxStep = 0, maxScreenStep = 0, totalScreenSteps = 0, maxRaw = 0;
        int frames = 0, reversed = 0, lost = 0;
        float began = Time.realtimeSinceStartup;
        bool captured = false;
        HeroCampTest.Input = new GameInput { MouseAim = true, Right = direction > 0 ? 1 : 0, Left = direction < 0 ? 1 : 0 };
        using (actor.Enter()) GameInput.Apply(HeroCampTest.Input);
        try
        {
            while (Time.realtimeSinceStartup - began < 1.05f)
            {
                yield return end;
                float x = CoopCamera.RenderPosition(player).x;
                float screen = x - camera.transform.position.x;
                float delta = (x - last) * direction;
                float screenStep = Mathf.Abs(screen - offset);
                maxStep = Mathf.Max(maxStep, Mathf.Abs(delta));
                maxRaw = Mathf.Max(maxRaw, Mathf.Abs(x - player.transform.position.x));
                maxBack = Mathf.Max(maxBack, -delta);
                if (delta < -.01f) reversed++;
                maxScreenStep = Mathf.Max(maxScreenStep, screenStep);
                totalScreenSteps += screenStep;
                last = x;
                offset = screen;
                if (!room.Host && !HeroDualCamp.Visible) lost++;
                frames++;
                if (!captured && Time.realtimeSinceStartup - began >= .45f)
                {
                    View(step, actor);
                    if (step == "out") Preview(step);
                    captured = true;
                }
            }
        }
        finally
        {
            HeroCampTest.Input = default;
            using (actor.Enter()) GameInput.Apply(new GameInput { MouseAim = true });
        }
        Record("campWalk", new { step, start, last, direction, frames, reversed, maxBack, maxStep,
            lost, maxScreenStep, totalScreenSteps, maxRaw });
        yield return new WaitForSecondsRealtime(.65f);
        yield return end;
        View("stop-" + step, room.Host ? ActorContexts.Actors[1] : actor);
    }

    internal static IEnumerator RunCamp(NetworkSession room)
    {
        Check(AudioListener.volume == 0 && HeroDualCombatBridge.Enabled, "muted camp presentation");
        var pair = room.Pair!;
        if (room.Host)
        {
            yield return Wait("hero entry ready", () => room.CanBeginHero);
            room.BeginHero();
        }
        yield return Wait("actors", () => CoopSession.Hero?.CampEntered == true && !CoopSession.Starting &&
            !LoadingPanel.Instance.gameObject.activeInHierarchy && (!room.Host || room.RemoteReady &&
            ActorContexts.Actors.Count == 2 && ActorContexts.Actors[1].Ready));
        var run = CoopSession.RequireHeroFlow();
        // The guest can enter the scene before the host finishes the opening
        // dialogue. Start the local control timeout only after both have arrived.
        Audio("arrived");
        Mark("actors" + room.Host);
        yield return Wait("both actors", () => Seen("actors" + !room.Host));
        if (!room.Host) yield return Wait("native camp ready", () => HeroDualCamp.Visible && Player.CurrentState.State == State.Normal, 20);
        yield return new WaitForSecondsRealtime(1);
        var local = ActorContexts.Primary!;
        var guest = room.Host ? ActorContexts.Actors[1] : local;
        Audio("first");
        yield return new WaitForEndOfFrame();
        View("first", guest);
        Preview("first");
        var focus = InputMgr.m_Focus;
        var window = AccessTools.Field(typeof(InputMgr), "s_WindowFocused");
        var before = window.GetValue(null);
        try
        {
            InputMgr.m_Focus = true;
            window.SetValue(null, true);
            var walls = HeroCamp.Walls;
            int dir = guest.Player.transform.position.x <= (walls.z + walls.w) * .5f ? 1 : -1;
            yield return Walk(room, local, dir, "out");
            yield return Walk(room, local, -dir, "back");
        }
        finally
        {
            InputMgr.m_Focus = focus;
            window.SetValue(null, before);
        }
        Audio("stopped");
        Mark("stopped" + room.Host);
        yield return Wait("both players stopped", () => Seen("stopped" + !room.Host), 10);
        if (!room.Host)
        {
            run.Trade.ToggleBag();
            yield return Wait("guest bag", () => run.Camp.Bags == 2 && !run.Trade.Awaiting &&
                run.Trade.LocalPage == TradePage.OuterBag && FuKaDaoJuPanel.m_Instance is {ShowDuration:false,RewardFinish:true} bag &&
                bag.gameObject.activeInHierarchy && !bag.Mask.activeSelf, 15);
            yield return new WaitForEndOfFrame();
            View("bag", guest);
            run.Trade.ToggleBag();
            yield return Wait("guest resumed", () => run.Camp.Bags == 0 && !run.Trade.Awaiting &&
                run.Trade.LocalPage == TradePage.None && HeroDualCamp.Visible, 15);
            Mark("resumed");
        }
        else yield return Wait("guest resumed", () => Seen("resumed"), 36);
        yield return new WaitForSecondsRealtime(.5f);
        yield return new WaitForEndOfFrame();
        View("resumed", guest);
        Preview("resumed");
        Audio("resumed");
        Mark("exit" + room.Host);
        yield return Wait("camp exit", () => Seen("exit" + !room.Host), 10);
        if (!room.Host) Plugin.Instance.LeaveRoom();
        yield return Wait("terminal disconnect", () => CoopSession.Hero == null && !Plugin.Instance.LeavingRoom);
        yield return Wait("journal flushed", () => pair.Store.PendingWrite.IsCompletedSuccessfully);
        yield return new WaitForSecondsRealtime(.75f);
        Audio("leave");
        Check(ActorContexts.Actors.Count == 0 && HeroDualCamp.Guest == null, "actors released");
        Plugin.Log.LogInfo("HERO CAMP PASS presentation");
        Application.Quit();
    }
}
