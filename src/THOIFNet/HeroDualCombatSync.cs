using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using HarmonyLib;
using LiteNetLib.Utils;
using Spine.Unity;
using UnityEngine;
using Object = UnityEngine.Object;

namespace THOIFNet;

// The guest owns the only simulated P2. The host's mirror has no Player,
// Rigidbody or colliders. Native enemies and player-shot contacts live on host.
internal static partial class HeroDualCombatSync
{
    private static uint epoch, lifeSeq, lastHit, lastShot, lastEffect;
    private static bool listeningForSpells;
    private static HeroDualLifeState? life;
    private static HeroPeerPosePacket pose;
    private static HeroExperienceCredit stageCredit, directCredit;
    private const double PoseTimeout = .5;
    private static double receivedAt;
    private static float nextPose;
    private static bool poseRejected;
    private static CircleCollider2D? core;
    private static SkeletonAnimation? mirror;
    private static Transform? fireCircle;
    private static Vector3 fireCircleScale;
    private static Transform? circleSource;
    private static Renderer[] circleRenderers = Array.Empty<Renderer>();
    private static byte shownCircleMask;
    private static SkeletonAnimationIndex? clips;
    private static readonly HeroReviveTracker revive = new();
    private static readonly HeroProxyHitFilter contacts = new();
    private static BossPerformanceBase? pullingBoss;
    private static Player? pulledPlayer;
    private static double pullDeadline;

    internal static bool Fighting => life != null && !life.TeamDown && !CoopSession.Starting &&
        !Plugin.Instance.LeavingRoom && (HeroDualCombatBridge.ArenaFighting ||
            CoopSession.HeroInFlow is { Leaving:false, Camp.Phase: CampPhase.Fighting }) &&
        NetworkSession.Instance is { Connected:true } room && epoch == room.Epoch;
    internal static bool CanPollPose => Fighting && !Plugin.Instance.Paused && HeroDualCombatBridge.HostSingleP1Active;
    private static bool Fresh => pose.LifeSeq != 0 && Time.realtimeSinceStartupAsDouble - receivedAt <= PoseTimeout;
    // A missing pose excludes P2 from collision and targeting, but cannot declare a death.
    private static bool GuestDown => life?.GuestDead == true || pose.Dead;
    internal static bool RemoteDead => GuestDown || !Fresh;
    internal static Vector3? Anchor => Fresh ? new Vector3(pose.PosX, pose.PosY, 0) : null;
    internal static Transform? LiveGuestTarget => Fighting && !RemoteDead && mirror ? mirror!.transform : null;
    internal static PlayerHud RemoteHud => new() {
        Hp = life?.GuestDead == true ? 0 : pose.Hp, MaxHp = pose.MaxHp, Level = pose.Level, Fragments = pose.Fragments, Coins = pose.Coins,
        Dead = GuestDown, Q = pose.LifeSeq == 0 ? -1 : pose.Q, E = pose.LifeSeq == 0 ? -1 : pose.E,
        QTimes = pose.QTimes, ETimes = pose.ETimes, CostQ = "", CostE = ""
    };

    private static Vector2 WorldCenter(CircleCollider2D circle) =>
        circle.transform.TransformPoint(circle.offset);

    private static float WorldRadius(CircleCollider2D circle)
    {
        var scale = circle.transform.lossyScale;
        return circle.radius * Mathf.Max(Mathf.Abs(scale.x), Mathf.Abs(scale.y));
    }

    internal static void Begin(uint currentEpoch, HeroDualLifeState lives)
    {
        Reset();
        epoch = currentEpoch;
        lifeSeq = 1;
        life = lives;
    }

    internal static bool Prepare(Player player)
    {
        core = player.GetComponentsInChildren<CircleCollider2D>(true).FirstOrDefault(c => c.CompareTag("PlayerCore"));
        if (!core && ActorContexts.Primary is { Id:2 } actor && actor.Root)
            core = actor.Root.GetComponentsInChildren<CircleCollider2D>(true).FirstOrDefault(c => c.CompareTag("PlayerCore"));
        if (!core) return false;
        if (!listeningForSpells)
        {
            EventMgr.RegisterEvent(EventName.DesPlayerRadiusEnemyBullets, PlayerClear);
            EventMgr.RegisterEvent(EventName.QLBJZD, AuxiliaryClear);
            EventMgr.RegisterEvent(EventName.JueDuiLingDu, AbsoluteZero);
            listeningForSpells = true;
        }
        nextPose = 0;
        return true;
    }

    internal static void Reset()
    {
        if (life != null) EncounterFlow.Clear();
        ResetArena();
        pullingBoss = null;
        ClearSupplies();
        if (listeningForSpells)
        {
            EventMgr.UnRegisterEvent(EventName.DesPlayerRadiusEnemyBullets, PlayerClear);
            EventMgr.UnRegisterEvent(EventName.QLBJZD, AuxiliaryClear);
            EventMgr.UnRegisterEvent(EventName.JueDuiLingDu, AbsoluteZero);
            listeningForSpells = false;
        }
        life = null;
        epoch = lifeSeq = 0;
        core = null;
        nextPose = 0;
        receivedAt = 0;
        poseRejected = false;
        clips = null;
        ClearLife();
        if (mirror)
        {
            DG.Tweening.DOTween.Kill(mirror!.transform, false);
            Object.Destroy(mirror.gameObject);
        }
        mirror = null;
        fireCircle = null;
        circleSource = null;
        circleRenderers = Array.Empty<Renderer>();
    }

    private static void ClearLife()
    {
        HideCircle();
        ReleasePull();
        sentWallsForLife = 0;
        movementHits.BeginStep(0);
        flightBomb = 0;
        ClearLasers();
        ClearSupplyHits();
        ReturnUnclaimedPickups();
        lastPickup = 0;
        directAttack = null;
        directCredit = default;
        pose = default;
        lastHit = lastShot = lastEffect = 0;
        stageCredit = default;
        contacts.Reset();
        overlaps.Clear();
        waitingForPose.Clear();
        revive.Reset();
        var bullets = hostPeerShots.Values.Concat(guestLocalShots.Values).Concat(pendingShots).ToArray();
        pendingShots.Clear();
        hostPeerShots.Clear();
        guestLocalShots.Clear();
        foreach (var shot in bullets) shot.Recycle();
    }

    internal static void Tick(NetworkSession room, HeroRun? run)
    {
        if (life == null) return;
        if (run?.Camp.Phase is CampPhase.Rewards or CampPhase.Terminal || life.TeamDown)
        {
            Reset();
            return;
        }
        if (!room.Host)
        {
            EncounterFlow.Update();
            ExpirePull();
            if (Fighting && HeroDualCombatBridge.GuestLocalCombatActive &&
                ActorContexts.Primary is { Id:2, CanSample:true, Dead:false } actor)
            {
                SendPose(room, actor);
                SendShots(room, actor);
            }
            return;
        }
        if (!Fighting || !HeroDualCombatBridge.HostSingleP1Active ||
            ActorContexts.Primary is not { CanSample:true } host)
        {
            HideCircle();
            revive.Reset();
            return;
        }
        SendArenaWalls(room);
        Present();
        PresentLasers();
        FlushWaitingShots(room);
        // The downed host still owns PausePanel, but no longer runs Player.Update.
        if (host.Dead && !Plugin.Instance.Paused && host.Player.CanOpenPauseTime > 0)
            host.Player.CanOpenPauseTime -= TimeManager.DeltaTime;
        // A death pose and its reliable result can arrive in either order.
        // Retire the submitted result before advancing the life sequence.
        // A temporary gap in poses suspends revival instead of losing its progress.
        if (host.Dead && !life.GuestDead && !Fresh) return;
        bool allyAlive = host.Dead ? !life.GuestDead :
            !life.HostDead && HeroDualCombatBridge.DownedGuestSubmitted;
        bool paused = Plugin.Instance.Paused || EncounterFlow.Frozen;
        if (!revive.Tick(Time.unscaledDeltaTime, paused, fighting:true,
                dead:host.Dead || life.GuestDead, allyAlive:allyAlive)) return;
        if (host.Dead)
        {
            Restore(host, new Vector2(pose.PosX, pose.PosY));
            life.Revive(host:true);
        }
        else
        {
            if (!HeroDualCombatBridge.BeginGuestRevive(run)) return;
            var at = host.Player.transform.position;
            ClearLife();
            lifeSeq++;
            Send(room, new HeroPeerAction { Kind = HeroCombatSyncKind.PeerRevive, Epoch = epoch,
                LifeSeq = lifeSeq, PosX = at.x, PosY = at.y, Hp = 1 });
        }
    }

    private static void Restore(CoopActor actor, Vector2 at)
    {
        CoopSession.RestoreActor(actor); // One HP in Hero, full HP in the arena.
        if (!CoopSession.Host && HeroDualCombatBridge.ArenaActive) BattlePanel.Instance.Show();
        using (actor.Enter()) HeroDualCombatBridge.PlaceArenaPlayer(actor.Player, at);
    }

    internal static void PushDeath()
    {
        ReleasePull();
        if (life != null && NetworkSession.Instance is { Connected:true } room && room.Epoch == epoch &&
            ActorContexts.Primary is { Id:2 } actor)
        {
            // An arena has no Hero result packet. A sequenced death pose
            // alone cannot commit the downed life or decide a team wipe.
            if (HeroDualCombatBridge.ArenaActive)
                Send(room, new HeroPeerAction { Kind = HeroCombatSyncKind.PeerDowned, Epoch = epoch, LifeSeq = lifeSeq });
            SendPose(room, actor);
        }
    }

    private static void SendPose(NetworkSession room, CoopActor actor)
    {
#if THOIFNET_TEST
        if (ArenaDualTest.DropGuestPose && !actor.Dead) return;
#endif
        if (!actor.CanSample) return;
        float now = Time.realtimeSinceStartup;
        using var scope = actor.Enter();
        var p = actor.Player;
        var state = (byte)(Player.CurrentState?.State ?? State.None);
        if (!actor.Dead) life!.ObserveGuestAlive();
        if (now < nextPose && (poseRejected || pose.Dead == actor.Dead && pose.StateByte == state &&
            pose.Invincible == p.Invincible)) return;
        // Keep the 60 Hz deadline even when one frame is late or a state change sends early.
        if (now >= nextPose) nextPose = Protocol.NextTick(nextPose, now, 1f / 60);
        if (!core && !Prepare(p)) return;
        var position = p.transform.position;
        // Skin and effect changes can rebuild Spine between two samples. Keep
        // sending health, hitbox and death even if there is no animation yet.
        var rig = Player.Spine ? Player.Spine.Anim : null;
        var skeleton = rig && rig.skeletonDataAsset ? rig.Skeleton : null;
        var track = skeleton != null ? rig!.AnimationState?.GetCurrent(0) : null;
        var body = Player.Rigidbody2D;
        var velocity = body ? body.linearVelocity : Vector2.zero;
        var center = WorldCenter(core!);
        ushort clip = 0;
        if (track?.Animation?.Name is string name)
            SkeletonAnimationIndex.For(skeleton!.Data).TryGetValue(name, out clip);
        var spell = SpellChange.Instance;
        var sample = new HeroPeerPosePacket {
            Epoch = epoch, LifeSeq = lifeSeq, PosX = position.x, PosY = position.y,
            VelX = velocity.x, VelY = velocity.y, CoreX = center.x, CoreY = center.y,
            CoreRadius = WorldRadius(core!),
            // Native movement turns the player transform around Y as well as flipping Spine.
            FacingRight = skeleton != null ? rig!.transform.TransformVector(Vector3.right).x * skeleton.ScaleX >= 0 : pose.FacingRight,
            ClipIndex = clip, ClipTime = clip != 0 ? track!.TrackTime : 0, ClipLoop = clip != 0 && track!.Loop,
            // Hero healing clamps to the run cap after item bonuses, which can exceed Player.MaxHP.
            Hp = actor.Dead ? 0 : p.CurHP, MaxHp = CoopSession.InHeroFlow ? actor.Data.勇者模式血量上限 : p.MaxHP,
            Level = p.CurLevel,
            Fragments = actor.Dead ? 0 : Mathf.Min(2, p.SnowflakeFragment),
            Coins = Mathf.Max(0, actor.Data.CoinInner), Q = actor.Data.Q, E = actor.Data.E,
            QTimes = spell ? Mathf.Clamp(spell.QTimes, -1, 9_999_999) : 0,
            ETimes = spell ? Mathf.Clamp(spell.ETimes, -1, 9_999_999) : 0,
            Invincible = p.Invincible, InvincibleTime = Mathf.Clamp(Mathf.Max(p.InvincibleTime, p.SpecialInvincibleTime), 0, 10000),
            Dead = actor.Dead, StateByte = state, SampleTime = now, DelayGrowthMs = room.Timing.DelayGrowthMs,
            EnemyBulletSpeedRate = actor.Dead ? 1 : Mathf.Clamp01(p.EnemyBulletSpeedRate),
            Disarm = actor.Dead ? 0 : Mathf.Max(0, p.JiaoXie)
        };
        if (sample.MovingAttack && !actor.Dead)
        {
            bool flight = state == (byte)State.Fly;
            sample.ImpactDamage = Mathf.Max(0, flight ? p.FlyDamage * p.FlyDamageRate : p.BuffContainer.SprintImpactDamage);
            sample.ImpactCooldown = flight ? Mathf.Max(0, p.FlyDamageCD) : 0;
            sample.FlightBomb = flight && p.TempBombTimes > 0;
            if (sample.ImpactDamage > 0)
            {
                sample.ImpactRate = p.DamageRate;
                sample.ImpactPropRate = ToolFun.GetDamageRate(DamageType.Prop);
            }
        }
        if (!actor.Dead)
        {
            sample.Lasers = CaptureLasers(actor, now);
            // Native FZCX waits before opening, and FZXS shrinks the circle
            // after the last shot. Neither shooting input nor shot events cover both.
            var shoot = p.PlayerShoot;
            var muzzle = shoot ? shoot.ShootDataSetting.FZ : null;
            if (muzzle != null && muzzle.transform.childCount > 0)
            {
                var circle = muzzle.transform.GetChild(0);
                if (circle.gameObject.activeInHierarchy && circle.localScale.x > 0)
                {
                    // FZCX switches the umbrella and other equipped visuals on
                    // this branch. A prefab alone cannot tell which ones P2 has.
                    if (circleSource != circle)
                    {
                        circleSource = circle;
                        circleRenderers = circle.GetComponentsInChildren<Renderer>(true);
                    }
                    for (int i = 0; i < circleRenderers.Length && i < 8; ++i)
                    {
                        var node = circleRenderers[i];
                        if (!node || !node.enabled || node.forceRenderingOff || !node.gameObject.activeInHierarchy || !node.sharedMaterial) continue;
                        var scale = node.transform.lossyScale;
                        if (Mathf.Abs(scale.x * scale.y) <= .000001f) continue;
                        // The umbrella and parry can leave an enabled renderer
                        // in the rig even with the corresponding item unequipped.
                        if (p.MonsterKasa && node.transform.IsChildOf(p.MonsterKasa.transform) && p.Kasa < 1) continue;
                        if (p.GDFJGo && node.transform.IsChildOf(p.GDFJGo.transform) && p.GDFJ < 1) continue;
                        if (node is SpriteRenderer sprite && (!sprite.sprite || sprite.color.a <= 0)) continue;
                        if (node is ParticleSystemRenderer && node.TryGetComponent<ParticleSystem>(out var particles) &&
                            !particles.isPlaying && particles.particleCount == 0) continue;
                        sample.CircleMask |= (byte)(1 << i);
                    }
                    if (sample.CircleMask != 0)
                    {
                        var offset = (muzzle.transform.position - position) * HeroPeerPosePacket.CircleUnits;
                        sample.CircleX = (short)Mathf.Clamp(Mathf.RoundToInt(offset.x), short.MinValue, short.MaxValue);
                        sample.CircleY = (short)Mathf.Clamp(Mathf.RoundToInt(offset.y), short.MinValue, short.MaxValue);
                        sample.CircleScale = (byte)Mathf.Clamp(Mathf.RoundToInt(circle.localScale.x * 255), 1, 255);
                        sample.CircleAngle = (byte)(Mathf.RoundToInt(muzzle.transform.eulerAngles.z * (256f / 360)) & 255);
                    }
                }
            }
        }
        poseRejected = !HeroCombatSyncCodec.IsValid(sample);
        if (poseRejected) return;
        HeroCombatSyncCodec.WritePose(room.BeginMessage(Message.HeroCombatPose), sample);
        if (room.SendLatestWritten(Message.HeroCombatPose)) pose = sample;
    }

    // Use the same short extrapolation window for the visible target and the
    // contact center. A stalled packet stream must not carry P2 across the arena.
    private static Vector2 MotionOffset(float age) => new Vector2(pose.VelX, pose.VelY) *
        Mathf.Clamp(age * Time.timeScale, 0, PoseHistory.ExtrapolationLimit);

    private static void Present()
    {
        if (RemoteDead)
        {
            HideCircle();
            if (mirror) mirror!.gameObject.SetActive(false);
            return;
        }
        var at = new Vector3(pose.PosX, pose.PosY, 0) +
            (Vector3)MotionOffset((float)(Time.realtimeSinceStartupAsDouble - receivedAt));
        if (!mirror)
        {
            var rig = Player.Spine ? Player.Spine.Anim : null;
            if (!rig || !rig.skeletonDataAsset || rig.Skeleton == null || !rig.TryGetComponent<MeshRenderer>(out var source)) return;
            mirror = SkeletonAnimation.NewSkeletonAnimationGameObject(rig.skeletonDataAsset);
            mirror.name = "Hero P2 mirror";
            mirror.timeScale = 0;
            mirror.Skeleton.SetSkin(rig.Skeleton.Skin);
            mirror.Skeleton.SetSlotsToSetupPose();
            var scale = rig.transform.lossyScale;
            mirror.transform.localScale = new Vector3(Mathf.Abs(scale.x), scale.y, scale.z);
            mirror.transform.position = at;
            mirror.gameObject.layer = rig.gameObject.layer;
            var renderer = mirror.GetComponent<MeshRenderer>();
            renderer.sortingLayerID = source.sortingLayerID;
            renderer.sortingOrder = source.sortingOrder - 1;
            clips = SkeletonAnimationIndex.For(rig.Skeleton.Data);
            PlayerMarkers.Bind(2, mirror);
        }
        var t = mirror!.transform;
        if (!mirror.gameObject.activeSelf || Vector3.Distance(t.position, at) > 4) t.position = at;
        else t.position = Vector3.Lerp(t.position, at, 1 - Mathf.Exp(-35 * Time.unscaledDeltaTime));
        mirror.gameObject.SetActive(true);
        if (mirror.Skeleton == null) return;
        mirror.Skeleton.ScaleX = pose.FacingRight ? 1 : -1;
        PresentCircle(t);
        if (pose.ClipIndex == 0 || pose.ClipIndex > clips!.Count || mirror.AnimationState == null) return;
        var clip = clips[pose.ClipIndex];
        var track = mirror.AnimationState.GetCurrent(0);
        if (track?.Animation?.Name != clip || track.Loop != pose.ClipLoop)
            track = mirror.AnimationState.SetAnimation(0, clip, pose.ClipLoop);
        track.TrackTime = pose.ClipTime;
        mirror.Update(0);
    }

    private static void HideCircle()
    {
        shownCircleMask = 0;
        if (fireCircle != null && fireCircle.gameObject.activeSelf) fireCircle.gameObject.SetActive(false);
    }

    private static void PresentCircle(Transform anchor)
    {
        if (pose.CircleScale == 0 || EncounterFlow.Frozen)
        {
            HideCircle();
            return;
        }
        if (fireCircle == null)
        {
            // P1's live copy can be hidden by a down or a different weapon.
            // Clone only the pristine visual branch, never an emitter or a Player.
            var template = EquipmentVisuals.PlayerTemplate;
            if (template == null) return;
            var shoot = template.GetComponentInChildren<PlayerShoot>(true);
            var muzzle = shoot ? shoot.ShootDataSetting.FZ : null;
            if (muzzle == null || muzzle.transform.childCount == 0) return;
            var holder = new GameObject("Hero P2 fire circle");
            holder.SetActive(false);
            fireCircle = holder.transform;
            // The mirror root is the Spine rig, not the native player's root.
            // Preserve the muzzle's scale even when these two parents differ.
            fireCircle.localScale = muzzle.transform.lossyScale;
            fireCircle.SetParent(anchor, true);
            fireCircleScale = fireCircle.localScale;
            var branch = Object.Instantiate(muzzle.transform.GetChild(0), fireCircle, false);
            branch.localScale = Vector3.one;
            branch.gameObject.SetActive(true);
            foreach (var script in branch.GetComponentsInChildren<MonoBehaviour>(true)) Object.DestroyImmediate(script);
            foreach (var animator in branch.GetComponentsInChildren<Animator>(true)) animator.enabled = false;
            foreach (var animation in branch.GetComponentsInChildren<UnityEngine.Animation>(true)) animation.enabled = false;
            foreach (var collider in branch.GetComponentsInChildren<Collider2D>(true)) Object.DestroyImmediate(collider);
            foreach (var body in branch.GetComponentsInChildren<Rigidbody2D>(true)) Object.DestroyImmediate(body);
            circleRenderers = branch.GetComponentsInChildren<Renderer>(true);
            shownCircleMask = 0;
            foreach (var effect in branch.GetComponentsInChildren<ParticleSystem>(true))
            {
                var main = effect.main;
                main.stopAction = ParticleSystemStopAction.None;
                var collision = effect.collision;
                collision.enabled = false;
                var trigger = effect.trigger;
                trigger.enabled = false;
            }
        }
        // The prefab's unbound Spine is parked offstage. Use the live offset
        // from the moving player, leaving the forward offset to the child.
        var offset = new Vector3(pose.CircleX, pose.CircleY, 0) / HeroPeerPosePacket.CircleUnits;
        fireCircle.SetPositionAndRotation(anchor.position + offset,
            Quaternion.AngleAxis(pose.CircleAngle * (360f / 256), Vector3.forward));
        fireCircle.localScale = fireCircleScale * (pose.CircleScale / 255f);
        if (shownCircleMask == pose.CircleMask) return;
        if (!fireCircle.gameObject.activeSelf) fireCircle.gameObject.SetActive(true);
        for (int i = 0; i < circleRenderers.Length; ++i)
        {
            var node = circleRenderers[i];
            if (!node) continue;
            bool visible = i < 8 && (pose.CircleMask & (1 << i)) != 0;
            node.forceRenderingOff = !visible;
            node.enabled = visible;
            if (!visible)
            {
                if (node.TryGetComponent<ParticleSystem>(out var hidden))
                    hidden.Stop(false, ParticleSystemStopBehavior.StopEmittingAndClear);
                continue;
            }
            if ((shownCircleMask & (1 << i)) != 0) continue;
            for (var t = node.transform; t && t != fireCircle; t = t.parent)
                if (!t.gameObject.activeSelf) t.gameObject.SetActive(true);
            if (node.TryGetComponent<ParticleSystem>(out var effect))
            {
                effect.Simulate(.10f, withChildren:false, restart:true);
                effect.Play(withChildren:false);
            }
        }
        shownCircleMask = pose.CircleMask;
    }

    // Continuous effects expire with the pose. One-off spell events use the
    // ordered channel so a missed pose cannot lose a clear or repeat a freeze.
    internal static void MergeGuestEffects(ref float speed, ref float disarm)
    {
        if (!Fighting || RemoteDead || pose.Hp <= 0) return;
        speed = Mathf.Min(speed, pose.EnemyBulletSpeedRate);
        disarm = Mathf.Max(disarm, pose.Disarm);
    }

    // The native iterator has already applied the pulse to Player.Instance.
    // Read its tween at that same yield, even when P1 is in the dead zone.
    [HarmonyPatch]
    private static class AttractionPulse
    {
        private static readonly Dictionary<Type, (FieldInfo Owner, Func<BossPerformanceBase, HeroPeerAction> Read)> pulses = new();

        private static IEnumerable<MethodBase> TargetMethods()
        {
            foreach (var method in Iterators<BossPerformance_Suika>(p => (p.MinDistance, p.Interval))) yield return method;
            foreach (var method in Iterators<BossPerformance_LL>(p => (p.MinDistance, p.Interval))) yield return method;
            foreach (var method in Iterators<BossPerformance_Kaguya>(p => (p.MinDistance, p.Interval))) yield return method;
        }

        private static IEnumerable<MethodBase> Iterators<T>(Func<T, (float Distance, float Interval)> limits)
            where T : BossPerformanceBase
        {
            for (int n = 1; n <= 3; n++)
            {
                var iterator = typeof(T).GetNestedTypes(BindingFlags.NonPublic | BindingFlags.Public)
                    .Single(type => type.Name.StartsWith("<Attraction" + n + ">", StringComparison.Ordinal));
                var strength = AccessTools.FieldRefAccess<T, float>("X" + n);
                pulses[iterator] = (AccessTools.Field(iterator, "<>4__this"), source => {
                    var owner = (T)source;
                    var (distance, interval) = limits(owner);
                    return new HeroPeerAction {
                        PosX = owner.Instance.transform.position.x, PullStrength = strength(owner),
                        PullMinDistance = distance, PullInterval = interval
                    };
                });
                yield return AccessTools.Method(iterator, "MoveNext");
            }
        }

        // The native Suika, Koishi and Kaguya iterators read both transforms
        // immediately after each wait, before the relay's postfix can run.
        private static bool Prefix(object __instance, out BossPerformanceBase? __state)
        {
            __state = null;
            if (!CoopSession.Active || !CoopSession.Host || CoopSession.Movement) return true;
            __state = pulses[__instance.GetType()].Owner.GetValue(__instance) as BossPerformanceBase;
            return __state != null && __state.Instance && Player.Instance;
        }

        private static void Postfix(object __instance, bool __result, BossPerformanceBase? __state)
        {
            if (__state == null || !__state.Instance || __state.Instance != Boss.Instance) return;
            pullingBoss = __result ? __state : null;
            SharePull(__result ? pulses[__instance.GetType()].Read(__state) : default);
        }
    }

    // Close can stop the coroutine without a final MoveNext.
    [HarmonyPatch]
    private static class AttractionClose
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.DeclaredMethod(typeof(BossPerformance_Suika), nameof(BossPerformanceBase.Close));
            yield return AccessTools.DeclaredMethod(typeof(BossPerformance_LL), nameof(BossPerformanceBase.Close));
            yield return AccessTools.DeclaredMethod(typeof(BossPerformance_Kaguya), nameof(BossPerformanceBase.Close));
        }

        private static void Postfix(BossPerformanceBase __instance)
        {
            if (!ReferenceEquals(__instance, pullingBoss)) return;
            pullingBoss = null;
            SharePull(default);
        }
    }

    private static void SharePull(HeroPeerAction pulse)
    {
        if (HeroDualCombatBridge.HostSingleP1Active)
        {
            if (!Fighting || life!.GuestDead) return;
            pulse.Kind = HeroCombatSyncKind.PeerAttraction;
            pulse.Epoch = epoch;
            pulse.LifeSeq = lifeSeq;
            Send(NetworkSession.Instance!, pulse);
            return;
        }
        foreach (var actor in ActorContexts.Actors)
            if (!actor.Destroying && actor.Player && actor.Player != Player.Instance) ApplyPull(actor, pulse);
    }

    private static void ApplyPull(CoopActor actor, in HeroPeerAction pulse)
    {
        var player = actor.Player;
        // Keep the native guard, sprint and movement code in control of velocity.
        float x = actor.Dead || player.Die || player.复活中 || player.御守 > 0
            ? 0 : pulse.AttractionAt(player.transform.position.x);
        player.Attraction = new Vector2(x, 0);
        pulledPlayer = x == 0 ? null : player;
        // WaitForSeconds uses scaled time. A pause must not consume this grace period.
        pullDeadline = Time.timeAsDouble + Math.Max(.5, 3 * pulse.PullInterval);
    }

    internal static void ExpirePull()
    {
        if (pulledPlayer && Time.timeAsDouble >= pullDeadline) ReleasePull();
    }

    private static void ReleasePull()
    {
        if (pulledPlayer) pulledPlayer!.Attraction = Vector2.zero;
        pulledPlayer = null;
    }

    private static object PlayerClear(object[] args)
    {
        if (Player.Heart && args is { Length: > 0 })
            SendClear(HeroCombatSyncKind.PeerClear, Player.Heart.position, args[args.Length > 1 ? 1 : 0]);
        return null!;
    }

    private static object AuxiliaryClear(object[] args)
    {
        if (args is { Length: >= 2 } && args[0] is Vector3 at)
            SendClear(HeroCombatSyncKind.PeerAuxiliaryClear, at, args[1]);
        return null!;
    }

    private static void SendClear(HeroCombatSyncKind kind, Vector3 at, object radius)
    {
        if (radius == null) return;
        SendEffect(new HeroPeerAction {
            Kind = kind, PosX = at.x, PosY = at.y,
            ClearRadius = radius is float value ? value : ToolFun.SoraToFloat(radius.ToString())
        });
    }

    private static readonly Action<Bullet> ClearByStages = AccessTools.MethodDelegate<Action<Bullet>>(
        AccessTools.Method(typeof(Bullet), "ClearByStages"));

    // OnDestoryEnemyBulletsByRadius reads the local Player.Heart and also clears
    // JuanRu bullets. Only an auxiliary's QLBJZD event can use its point directly.
    internal static int ClearPlayerRadius(Bullet[] bullets, Vector2 center, float radius)
    {
        int count = 0;
        foreach (var bullet in bullets)
        {
            if (!bullet || !(bullet.isFromEnemy || bullet.JuanRu) || bullet.isDestoryed ||
                !bullet.gameObject.activeInHierarchy || Vector2.Distance(bullet.transform.position, center) >= radius) continue;
            ClearByStages(bullet);
            if (bullet.isDestoryed) count++;
        }
        return count;
    }

    private static object AbsoluteZero(object[] args)
    {
        SendEffect(new HeroPeerAction { Kind = HeroCombatSyncKind.PeerFreeze });
        return null!;
    }

    private static void SendEffect(HeroPeerAction effect)
    {
        if (!Fighting || !HeroDualCombatBridge.GuestLocalCombatActive || life!.GuestDead) return;
        effect.Epoch = epoch;
        effect.LifeSeq = lifeSeq;
        effect.EffectId = lastEffect + 1;
        if (Send(NetworkSession.Instance!, effect)) lastEffect = effect.EffectId;
    }

    private static bool Send(NetworkSession room, HeroPeerAction a)
    {
        if (!room.Connected || room.Epoch != a.Epoch || !HeroCombatSyncCodec.IsValid(a)) return false;
        HeroCombatSyncCodec.Write(room.BeginMessage(Message.HeroCombatSync), a);
        room.SendWritten(Message.HeroCombatSync);
        return true;
    }

    internal static void SendArenaStage(HeroCombatSyncKind kind, Vector2 at = default)
    {
        if (!CoopSession.Host || !Fighting) return;
        Send(NetworkSession.Instance!, new HeroPeerAction {
            Kind = kind, Epoch = epoch, LifeSeq = lifeSeq, PosX = at.x, PosY = at.y
        });
    }

    internal static void Receive(NetworkSession room, Message type, NetDataReader reader, double arrival)
    {
        if (type == Message.HeroCombatPose)
        {
            // Never let a rejected or out-of-order sample overwrite live beam data.
            var buffer = ReferenceEquals(pose.Lasers.Active, lasersA) ? lasersB : lasersA;
            if (!HeroCombatSyncCodec.ReadPose(reader, epoch, lifeSeq, out var sample, buffer) || !room.Host ||
                room.Epoch != epoch || life == null || life.TeamDown || CoopSession.InBossFlow && CoopSession.Finished ||
                sample.SampleTime < pose.SampleTime) return;
            float now = Time.realtimeSinceStartup;
            float age = room.ObserveGuestSample(sample.SampleTime, (float)arrival, now, sample.DelayGrowthMs);
            if (age > PoseTimeout) return;
            if (!sample.Dead && life.GuestDead)
            {
                if (HeroDualCombatBridge.DownedGuestSubmitted) return;
                life.ObserveGuestAlive();
                revive.Reset();
            }
            pose = sample;
            receivedAt = Math.Min(arrival, now - age);
            if (sample.Dead && !life.GuestDead && CoopSession.HeroInFlow is HeroRun run)
                HeroDualCombatBridge.RecordDeath(run, host:false);
            return;
        }
        if (!HeroCombatSyncCodec.Read(reader, epoch, lifeSeq, out var a)) return;
        if (!room.Host && a.Kind == HeroCombatSyncKind.PeerWalls)
        {
            // The initial boundary precedes CampState.Fighting / Presentation.Combat.
            if (room.Epoch == epoch && room.Connected && !Plugin.Instance.LeavingRoom &&
                HeroDualCombatBridge.GuestLocalCombatActive && ActorContexts.Primary is { Id:2, Initialized:true })
                ApplyArenaWalls(a);
            return;
        }
        if (!Fighting) return;
        if (room.Host)
        {
            if (!HeroDualCombatBridge.HostSingleP1Active) return;
            if (a.Kind == HeroCombatSyncKind.PeerDowned)
            {
                if (HeroDualCombatBridge.ArenaFighting && !life!.GuestDead)
                {
                    ReturnUnclaimedPickups();
                    HeroDualCombatBridge.RecordDeath(null, host:false);
                }
                return;
            }
            if (a.Kind == HeroCombatSyncKind.PeerPickup)
            {
                ConfirmPickup(a);
                return;
            }
            if (a.Kind is HeroCombatSyncKind.PeerClear or HeroCombatSyncKind.PeerAuxiliaryClear or
                HeroCombatSyncKind.PeerFreeze or HeroCombatSyncKind.PeerSupply)
            {
                // A death pose may overtake the last cast. Its ordered death
                // report shares this channel and is the boundary for effects.
                if (a.EffectId <= lastEffect || !HeroDualCombatBridge.GuestInitReady ||
                    HeroDualCombatBridge.DownedGuestSubmitted) return;
                lastEffect = a.EffectId;
                if (a.Kind == HeroCombatSyncKind.PeerSupply)
                    SpawnSupply(a.PosX, a);
                else if (a.Kind == HeroCombatSyncKind.PeerClear)
                    ClearPlayerRadius(Object.FindObjectsByType<Bullet>(FindObjectsSortMode.None),
                        new Vector2(a.PosX, a.PosY), a.ClearRadius);
                else if (a.Kind == HeroCombatSyncKind.PeerAuxiliaryClear)
                    EventMgr.ExecuteEvent(EventName.QLBJZD, new object[] { new Vector3(a.PosX, a.PosY, 0), a.ClearRadius });
                else
                    EventMgr.ExecuteEvent(EventName.JueDuiLingDu);
                return;
            }
            if (a.Kind != HeroCombatSyncKind.PeerShot || a.ShotId <= lastShot) return;
            lastShot = a.ShotId;
            // Reliable shots can overtake the first sequenced pose, including after a revive.
            // The mirror is created in Tick, after the current batch of packets is drained.
            // As with a cast, a shot received before the ordered death report
            // was fired while alive even if the death pose arrived first.
            if (HeroDualCombatBridge.DownedGuestSubmitted || waitingForPose.Count >= LiteNetLib.NetConstants.DefaultWindowSize)
                EndShot(room, a.ShotId);
            else if (!Fresh || !mirror || waitingForPose.Count != 0)
                waitingForPose.Enqueue((a, arrival));
            else
                SpawnProxy(room, a);
            return;
        }
        // An ordered hit, stage change or revive can arrive during OnDestroy.
        // Its life number alone does not establish that the local body is usable.
        if (ActorContexts.Primary is not { Id:2, CanSample:true } actor ||
            !actor.Root || actor.Player != Player.Instance ||
            !HeroDualCombatBridge.GuestLocalCombatActive && a.Kind != HeroCombatSyncKind.PeerRevive) return;
        switch (a.Kind)
        {
            case HeroCombatSyncKind.PeerFlightBomb:
                if (a.EffectId <= flightBomb || actor.Dead) return;
                flightBomb = a.EffectId;
                using (actor.Enter())
                {
                    var heart = actor.Root.GetComponentInChildren<PlayerHeart>(true);
                    if (heart) heart.Bomb();
                }
                break;
            case HeroCombatSyncKind.PeerStageLock:
            case HeroCombatSyncKind.PeerStageRelease:
                EncounterFlow.ApplyGuestStage(actor, a.Kind == HeroCombatSyncKind.PeerStageLock, new Vector2(a.PosX, a.PosY));
                break;
            case HeroCombatSyncKind.PeerStageEntry:
                actor.Player.StageNoHit = 1;
                break;
            case HeroCombatSyncKind.PeerPickup:
                ApplyPickup(actor, a);
                break;
            case HeroCombatSyncKind.PeerAttraction:
                ApplyPull(actor, a);
                break;
            case HeroCombatSyncKind.PeerHit:
                if (a.HitId <= lastHit || actor.Dead) return;
                lastHit = a.HitId;
                using (actor.Enter())
                {
                    if (actor.Player.Invincible || Player.CurrentState?.State != State.Normal) return;
                    if (a.InstantKill) actor.Player.DieFun(null, hitEffect:true);
                    else if (a.HitKind == HeroHitKind.Body)
                    {
                        if (actor.Player.当前持续伤害CD <= 0) actor.Player.NewHit();
                    }
                    else actor.Player.Hit(null, a.Amount);
                }
                break;
            case HeroCombatSyncKind.PeerRevive:
                // Adopt the new sequence even if a native lifeline won the race.
                if (!HeroDualCombatBridge.ResumeGuest(a.Epoch, ref lifeSeq, a.LifeSeq)) return;
                ClearLife();
                if (actor.Dead) Restore(actor, new Vector2(a.PosX, a.PosY));
                nextPose = 0;
                SendPose(room, actor);
                break;
            case HeroCombatSyncKind.PeerCredit:
            case HeroCombatSyncKind.PeerDirectCredit:
                float delta;
                if (a.Kind == HeroCombatSyncKind.PeerDirectCredit) delta = directCredit.Receive(a.Exp);
                else if (guestLocalShots.TryGetValue(a.ShotId, out var hit)) delta = hit.Credit.Receive(a.Exp);
                else return;
                if (delta == 0) return;
                using (actor.Enter())
                {
                    actor.Player.CurExp += delta;
                    actor.Player.增加氛围(delta);
                }
                break;
            case HeroCombatSyncKind.PeerStageCredit:
                // Boss.Next grants stage XP without the shot's atmosphere bonus.
                float gain = stageCredit.Receive(a.Exp);
                if (gain > 0)
                    using (actor.Enter()) actor.Player.CurExp += gain;
                break;
            case HeroCombatSyncKind.PeerShotEnd:
                if (guestLocalShots.Remove(a.ShotId, out var shot)) shot.Recycle();
                break;
        }
    }

    private static readonly List<Collider2D> overlaps = new(16);

    internal static void CheckGuestContacts()
    {
        if (!Fighting || RemoteDead || Plugin.Instance.Paused || EncounterFlow.Frozen) return;
        float age = Mathf.Max(0, (float)(Time.realtimeSinceStartupAsDouble - receivedAt));
        var center = new Vector2(pose.CoreX, pose.CoreY) + MotionOffset(age);
        double now = Time.timeAsDouble;
        // Timed immunity ages with the pose. Some native states instead grant
        // immunity with both counters at zero, until the next state sample.
        float remaining = pose.InvincibleTime - age;
        bool protectedByPose = pose.Invincible && (pose.InvincibleTime == 0 || remaining > 0);
        contacts.BeginStep(now, protectedByPose, remaining);
        bool current = movementHits.BeginStep(pose.StateByte, age);
        bool impact = current && pose.MovingAttack && pose.ImpactDamage > 0;
        bool normal = pose.StateByte == (byte)State.Normal;
        if (!impact && !normal && !(pose.MovingAttack && rewards.Count != 0)) return;
        // P2 uses the same PlayerCore as P1. Trigger events follow the contact
        // matrix, independently of raycast visibility and queriesHitTriggers.
        var filter = new ContactFilter2D { useTriggers = true };
        if (Player.Heart)
            filter.SetLayerMask(Physics2D.GetLayerCollisionMask(Player.Heart.gameObject.layer));
        Physics2D.OverlapCircle(center, pose.CoreRadius, filter, overlaps);
        if (rewards.Count != 0) OfferPickups();
        for (int i = 0; i < overlaps.Count; i++)
        {
            var collider = overlaps[i];
            if (!collider || !collider.isActiveAndEnabled) continue;
            if (impact)
            {
                ApplyMovementHit(collider, center, now);
                if (life == null || life.TeamDown) break;
                continue;
            }
            if (!normal) continue;
            var bullet = ProjectileOwners.FindBullet(collider);
            bool instant = collider.CompareTag("秒杀");
            int amount = 1;
            Patrol? ram = null;
            if (bullet)
            {
                if (!bullet!.isFromEnemy || !bullet.CanInteraction || !bullet.CanHitTarget || bullet.isDestoryed) continue;
                amount = ProjectileDamagePatch.Amount(bullet.Damage);
            }
            else if (!instant && !Contact(collider, out amount, out ram)) continue;
            bool continuous = !bullet && !ram;
            bool body = continuous && !instant && (collider.CompareTag("BossCore") || collider.CompareTag("EnemyClone"));
            if (!contacts.Enter(collider.GetInstanceID(), bullet ? bullet!.LifecycleVersion : 0, now, continuous, body)) continue;
            Send(NetworkSession.Instance!, new HeroPeerAction { Kind = HeroCombatSyncKind.PeerHit,
                Epoch = epoch, LifeSeq = lifeSeq, HitId = ++lastHit, Amount = amount,
                HitKind = instant ? HeroHitKind.InstantKill : body ? HeroHitKind.Body : HeroHitKind.Damage });
            if (bullet && bullet!.CanBeBlockByPlayer) AssetUtil.Recycle(bullet);
            if (ram) ram!.Hit(9999f);
        }
        overlaps.Clear();
    }

    // PlayerHeart.OnTriggerStay2D and Patrol.OnTriggerEnter2D. Body
    // colliders and attacks have different exclusions in the native game.
    private static readonly Func<Patrol, bool> Excluded = AccessTools.MethodDelegate<Func<Patrol, bool>>(
        AccessTools.PropertyGetter(typeof(Patrol), "IsEncounterExcluded"));

    private static bool Contact(Collider2D c, out int amount, out Patrol? ram)
    {
        ram = null;
        amount = 1;
        var patrol = c.GetComponentInParent<Patrol>();
        if (patrol && !patrol!.SuppressesBodyContactDamage && patrol.name.Contains("撞击型"))
        {
            ram = patrol;
            return true;
        }
        if (c.name.Contains("击飞")) return false;
        switch (c.tag)
        {
            case "EnemyAttack":
                return !(patrol && Excluded(patrol!)) &&
                    !(c.GetComponentInParent<Boss>() && Boss.Instance && Boss.Instance.CantHitPlayer);
            case "EnemyClone":
            case "BossCore":
                if (c.name.Contains("不对主角造成伤害") || patrol && patrol!.SuppressesBodyContactDamage) return false;
                if ((c.CompareTag("BossCore") || c.GetComponentInParent<BossPart>()) &&
                    Boss.Instance && Boss.Instance.CantHitPlayer) return false;
                if (c.CompareTag("BossCore")) return true;
                var cultist = c.GetComponentInParent<CultistController>();
                return !(patrol && Excluded(patrol!)) && !(cultist && cultist!.SuppressesBodyContactDamage);
            case "EnemyLaser":
                if (c.name.Contains("哆来咪高伤害激光")) amount = 2;
                return true;
            case "Bomb": return true;
            default: return false;
        }
    }

    private sealed class Shot
    {
        internal readonly Bullet Bullet;
        internal readonly uint Lifetime;
        internal uint Id;
        internal float Rate, TypeRate;
        internal DamageType DamageType;
        internal Vector2 Origin;
        internal float Angle;
        internal HeroExperienceCredit Credit;
        internal int ContactDepth;
        internal bool Retired;

        internal Shot(Bullet bullet)
        {
            Bullet = bullet;
            Lifetime = bullet.LifecycleVersion;
        }

        internal bool Active => Bullet && Bullet.IsCurrentLifetime(Lifetime);
        internal void Recycle()
        {
            if (Active && !Bullet.isDestoryed) AssetUtil.Recycle(Bullet);
        }
    }

    // The native Move implementation reads the serialized field, not
    // Bullet.AffectedBySpeedRate (a separate auto-property).
    private static readonly AccessTools.FieldRef<Bullet, bool> affectedBySpeedRate =
        AccessTools.FieldRefAccess<Bullet, bool>("affectedBySpeedRate");
    private static readonly List<Shot> pendingShots = new();
    private static readonly Queue<(HeroPeerAction Shot, double Arrival)> waitingForPose = new();
    private static readonly Dictionary<uint, Shot> guestLocalShots = new();
    private static readonly Dictionary<Bullet, Shot> hostPeerShots = new();
    private readonly struct PeerDirectAttack
    {
        internal readonly DamageType DamageType;
        internal readonly float Rate, TypeRate;
        internal PeerDirectAttack(DamageType damageType, float rate, float typeRate)
        {
            DamageType = damageType;
            Rate = rate;
            TypeRate = typeRate;
        }
    }

    private static Shot? contact;
    private static PeerDirectAttack? directAttack;
    internal static bool PeerContact => contact != null || directAttack.HasValue;
    internal static bool IsProxy(GameObject root) => hostPeerShots.Count != 0 &&
        root.TryGetComponent<Bullet>(out var bullet) && hostPeerShots.ContainsKey(bullet);

    // BulletEmitter assigns BulletType after the callback that invokes InitFinish.
    // Save the origin now and read the final ID on the next tick.
    internal static void LocalShot(Bullet bullet)
    {
        if (bullet.isFromEnemy || !Fighting || !HeroDualCombatBridge.GuestLocalCombatActive || life!.GuestDead) return;
        var t = bullet.transform;
        pendingShots.Add(new Shot(bullet) { Origin = t.position, Angle = t.eulerAngles.z });
    }

    private static void SendShots(NetworkSession room, CoopActor actor)
    {
        if (pendingShots.Count == 0) return;
        try
        {
            using var scope = actor.Enter();
            foreach (var shot in pendingShots)
            {
                var bullet = shot.Bullet;
                if (!shot.Active || bullet.isFromEnemy || bullet.isDestoryed || bullet.BulletType is EnumBullet.None or EnumBullet.A999) continue;
                var packet = new HeroPeerAction {
                    Kind = HeroCombatSyncKind.PeerShot, Epoch = epoch, LifeSeq = lifeSeq,
                    ShotId = lastShot + 1, BulletType = (int)bullet.BulletType,
                    PosX = shot.Origin.x, PosY = shot.Origin.y, Angle = shot.Angle,
                    Speed = HeroShotSpeed.Effective(bullet.Velocity, affectedBySpeedRate(bullet), actor.Player.PlayerBulletSpeedRate),
                    Damage = bullet.Damage, Exp = bullet.Exp, DamageRate = actor.Player.DamageRate,
                    DamageType = (byte)bullet.DamageType, TypeRate = ToolFun.GetDamageRate(bullet.DamageType),
                    Scale = Mathf.Abs(bullet.transform.localScale.x)
                };
                if (!Send(room, packet)) continue;
                lastShot = shot.Id = packet.ShotId;
                guestLocalShots.Add(shot.Id, shot);
            }
        }
        finally { pendingShots.Clear(); }
    }

    private static void EndShot(NetworkSession room, uint id) =>
        Send(room, new HeroPeerAction { Kind = HeroCombatSyncKind.PeerShotEnd, Epoch = epoch, LifeSeq = lifeSeq, ShotId = id });

    private static void FlushWaitingShots(NetworkSession room)
    {
        while (waitingForPose.Count != 0)
        {
            var (shot, arrival) = waitingForPose.Peek();
            bool expired = Time.realtimeSinceStartupAsDouble - arrival > PoseTimeout;
            if (!expired && !Fresh && !HeroDualCombatBridge.DownedGuestSubmitted) break;
            waitingForPose.Dequeue();
            if (expired || !Fresh || !mirror) EndShot(room, shot.ShotId);
            else SpawnProxy(room, shot);
        }
    }

    private static void SpawnProxy(NetworkSession room, HeroPeerAction a)
    {
        var type = (EnumBullet)a.BulletType;
        var at = new Vector2(a.PosX, a.PosY);
        if (!Fresh || Vector2.Distance(at, new Vector2(pose.PosX, pose.PosY)) > 20 ||
            !Enum.IsDefined(typeof(EnumBullet), type) || !DataMgr.BulletPathDic.ContainsKey(type))
        {
            EndShot(room, a.ShotId);
            return;
        }

        bool Current() => Fighting && room == NetworkSession.Instance && epoch == a.Epoch && lifeSeq == a.LifeSeq;
        AssetUtil.SpawnBulletSync(type, bullet =>
        {
            if (!Current())
            {
                if (bullet) AssetUtil.Recycle(bullet);
                return;
            }
            if (!bullet || !mirror)
            {
                if (bullet) AssetUtil.Recycle(bullet);
                EndShot(room, a.ShotId);
                return;
            }
            hostPeerShots.Add(bullet, new Shot(bullet) {
                Id = a.ShotId, Rate = a.DamageRate, DamageType = (DamageType)a.DamageType, TypeRate = a.TypeRate
            });
            bullet.BulletType = type;
            bullet.isFromEnemy = false;
            bullet.持有者 = mirror!.name;
            bullet.临时伤害倍率 = 1;
            bullet.DamageType = (DamageType)a.DamageType;
            bullet.Damage = a.Damage;
            bullet.Exp = a.Exp;
            bullet.Velocity = a.Speed;
            bullet.transform.SetPositionAndRotation(at, Quaternion.Euler(0, 0, a.Angle));
            bullet.ClearToil();
            bullet.InitFinish(mirror!.transform);
            bullet.transform.localScale = Vector3.one * a.Scale;
        }, canCreate: Current);
    }

    [HarmonyPatch(typeof(Bullet), nameof(Bullet.OnRecycle))]
    private static class Recycled
    {
        private static void Prefix(Bullet __instance)
        {
            if (hostPeerShots.Count == 0 || !hostPeerShots.Remove(__instance, out var shot)) return;
            // OnHitEnemy can recycle before Boss.Hit awards XP. The contact
            // finalizer sends End after Credit on that same reliable channel.
            shot.Retired = true;
            if (shot.ContactDepth == 0 && Fighting) EndShot(NetworkSession.Instance!, shot.Id);
        }
    }

    [HarmonyPatch]
    private static class ContactScope
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Bullet), "OnTriggerEnter2D");
            foreach (var method in typeof(Bullet).GetMethods().Where(m => m.Name == nameof(Bullet.OnHit)))
                yield return method;
        }

        [HarmonyPriority(Priority.First)]
        private static void Prefix(Bullet __instance, out Shot? __state)
        {
            __state = contact;
            contact = null;
            if (hostPeerShots.Count == 0) return;
            hostPeerShots.TryGetValue(__instance, out contact);
            if (contact != null) contact.ContactDepth++;
        }

        private static Exception? Finalizer(Exception? __exception, Shot? __state)
        {
            var shot = contact;
            contact = __state;
            if (shot != null && --shot.ContactDepth == 0 && shot.Retired && Fighting)
                EndShot(NetworkSession.Instance!, shot.Id);
            return __exception;
        }
    }

    internal static void CreditStage(float amount)
    {
        if (!Fighting) return;
        var credit = stageCredit;
        if (!credit.Add(amount)) return;
        if (Send(NetworkSession.Instance!, new HeroPeerAction {
            Kind = HeroCombatSyncKind.PeerStageCredit, Epoch = epoch, LifeSeq = lifeSeq, Exp = credit.Total
        })) stageCredit = credit;
    }

    internal static void Credit(float amount)
    {
        if (!PeerContact || !Fighting) return;
        var shot = contact;
        var credit = shot?.Credit ?? directCredit;
        if (!credit.Add(amount)) return;
        if (!Send(NetworkSession.Instance!, new HeroPeerAction {
            Kind = shot != null ? HeroCombatSyncKind.PeerCredit : HeroCombatSyncKind.PeerDirectCredit,
            Epoch = epoch, LifeSeq = lifeSeq, ShotId = shot?.Id ?? 0, Exp = credit.Total })) return;
        if (shot != null) shot.Credit = credit;
        else directCredit = credit;
    }

    // Native code checks affectedBySpeedRate before reading this multiplier.
    // Keep that branch and leave P1 shots alone. P2 already supplied effective
    // speed, so the host uses unit rate for both movement and initial damping.
    [HarmonyPatch]
    private static class ProxySpeed
    {
        private static bool Prepare() => HeroDualCombatBridge.EnabledAtStartup;
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Bullet), "Move");
            yield return AccessTools.Method(typeof(Bullet), "FixedUpdate");
            yield return AccessTools.Method(typeof(Bullet), nameof(Bullet.InitFinish));
        }

        private static float Rate(float native, Bullet bullet) =>
            HeroShotSpeed.LocalRate(native, hostPeerShots.Count != 0 && hostPeerShots.ContainsKey(bullet));

        private static IEnumerable<CodeInstruction> Transpiler(IEnumerable<CodeInstruction> code)
        {
            var getter = AccessTools.PropertyGetter(typeof(Player), nameof(Player.PlayerBulletSpeedRate));
            var rate = AccessTools.Method(typeof(ProxySpeed), nameof(Rate));
            foreach (var instruction in code)
            {
                yield return instruction;
                if (!instruction.Calls(getter)) continue;
                yield return new CodeInstruction(OpCodes.Ldarg_0);
                yield return new CodeInstruction(OpCodes.Call, rate);
            }
        }
    }

    // Boss.Hit and Patrol.Hit read both DamageRate and the attack-specific
    // multiplier from Player.Instance. Keep the target's own spell coefficient.
    [HarmonyPatch(typeof(ToolFun), nameof(ToolFun.GetDamageRate))]
    private static class PeerAttackRate
    {
        private static bool Prefix(DamageType __0, float __1, ref float __result)
        {
            if (__0 == DamageType.None || (contact?.DamageType ?? directAttack?.DamageType) != __0) return true;
            float rate = contact?.TypeRate ?? directAttack.GetValueOrDefault().TypeRate;
            __result = __0 == DamageType.SpellCard ? rate * __1 : rate;
            return false;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.DamageRate), MethodType.Getter)]
    private static class PeerDamage
    {
        private static void Postfix(ref float __result)
        {
            if (contact != null) __result = contact.Rate;
            else if (directAttack is PeerDirectAttack attack) __result = attack.Rate;
        }
    }
}
