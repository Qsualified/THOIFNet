using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using LiteNetLib.Utils;
using UnityEngine;
using Object = UnityEngine.Object;

namespace THOIFNet;

internal static partial class HeroDualCombatSync
{
    // Both sides use the same player prefab, including inactive level emitters.
    // Read the actual beam, not the equipped card or trigger button: a Diary
    // roll can fire a different weapon and a wide laser has a delayed duration.
    private static readonly AccessTools.FieldRef<PlayerLaserEmitter, GameObject> ordinaryLaser =
        AccessTools.FieldRefAccess<PlayerLaserEmitter, GameObject>("Laser");
    private static readonly Action<PlayerLaserEmitter, float> HideOrdinaryLaser =
        AccessTools.MethodDelegate<Action<PlayerLaserEmitter, float>>(AccessTools.Method(typeof(PlayerLaserEmitter), "JGXS"));
    private static readonly Action<PlayerLaserEmitter> ReleaseLaserAudio =
        AccessTools.MethodDelegate<Action<PlayerLaserEmitter>>(AccessTools.Method(typeof(PlayerLaserEmitter), "OnDisable"));
    private static readonly HeroPeerLaser[] lasersA = new HeroPeerLaser[HeroPeerLasers.Limit];
    private static readonly HeroPeerLaser[] lasersB = new HeroPeerLaser[HeroPeerLasers.Limit];
    private static PlayerLaserEmitter[]? laserSources;
    private static PlayerJG?[]? localLasers;
    private static readonly Dictionary<PlayerJG, LaserReply> laserReplies = new();

    private struct LaserReply
    {
        internal float Opened, SampleTime;
        internal uint Sequence;
        internal BeamState Clip;
    }

    // Called just before marking the local actor dead. StopAllCoroutines alone
    // leaves the wide laser's delayed tasks, 99-second lock and looping audio.
    internal static void StopActorLasers(CoopActor actor)
    {
        if (!actor.Root) return;
        foreach (var emitter in actor.Root.GetComponentsInChildren<PlayerLaserEmitter>(true))
        {
            if (!emitter) continue;
            var root = emitter.AllShow ? emitter.BigLaserData.Duration : ordinaryLaser(emitter);
            // A fade can hide the beam one frame before Update recycles its audio.
            if (emitter.m_Audio) ReleaseLaserAudio(emitter);
            if (emitter._time <= 0 && (!root || !root.activeInHierarchy)) continue;
            emitter.StopShoot();
            emitter._time = 0;
            if (!emitter.AllShow && root && root.activeInHierarchy)
            {
                // JGXS dereferences the active PlayerJG child, which can already be gone.
                if (root.GetComponentInChildren<PlayerJG>()) HideOrdinaryLaser(emitter, 0);
                DG.Tweening.DOTween.Kill(root.transform, false);
                root.SetActive(false);
            }
        }
        // Only PlayerJG sets smoothing. Its delayed reset can still be pending
        // for 500 ms after both the beam and its loop audio are gone.
        if (actor.Player && actor.Player.PlayerShoot)
            actor.Player.PlayerShoot.ShootDataSetting.ShootAngleFollowSpeed = 0;
    }

    private static HeroPeerLasers CaptureLasers(CoopActor actor, float now)
    {
        var sources = laserSources ??= actor.Root.GetComponentsInChildren<PlayerLaserEmitter>(true);
        var local = localLasers ??= new PlayerJG?[sources.Length];
        int count = 0;
        for (int i = 0; i < sources.Length && i <= byte.MaxValue; ++i)
        {
            var emitter = sources[i];
            if (!emitter) continue;
            var root = emitter.AllShow ? emitter.BigLaserData.Duration : ordinaryLaser(emitter);
            if (!root || !root.activeInHierarchy) continue;
            var beam = local[i];
            if (!beam) local[i] = beam = root.GetComponentInChildren<PlayerJG>(true);
            if (beam == null || !beam.isActiveAndEnabled) continue;
            if (!laserReplies.ContainsKey(beam)) laserReplies.Add(beam, new LaserReply { Opened = now });
            var at = root.transform.position;
            lasersA[count++] = new HeroPeerLaser {
                Emitter = (byte)i, PosX = at.x, PosY = at.y, TypeRate = ToolFun.GetDamageRate(beam.DamageType)
            };
            if (count == lasersA.Length) break;
        }
        if (count == 0) return default;
        var player = actor.Player;
        var shoot = player.PlayerShoot;
        if (!shoot) return default;
        var frame = new HeroPeerLasers {
            Active = lasersA, Count = (byte)count, Angle = Mathf.Repeat(shoot.m_ShootAngle, 360f),
            DamageRate = player.DamageRate, IntervalRate = player.ShootIntervalRate,
            IceRate = player.IcelaserDamageRate, Scale = player.PlayerBulletScaleRate
        };
        // A bad visual sample must never suppress movement, death or revival.
        return HeroCombatSyncCodec.IsValid(frame) ? frame : default;
    }

    private sealed class LaserProxy
    {
        internal readonly PlayerLaserEmitter Source;
        internal readonly GameObject Root;
        internal readonly PlayerJG Beam;
        internal readonly byte Emitter;
        internal float SampleTime;
        internal BeamState Clip;

        internal LaserProxy(byte emitter, PlayerLaserEmitter source, GameObject prefab, Transform staging)
        {
            Emitter = emitter;
            Source = source;
            Root = Object.Instantiate(prefab, staging);
            Root.SetActive(false);
            Root.transform.SetParent(null, false);
            Beam = Root.GetComponentInChildren<PlayerJG>(true);
            Beam.Smooth = source.Smooth;
            laserOwners.Add(Beam, this);
        }

        internal void Retire()
        {
            if (!Root) return;
            // Keep ownership through OnDisable so this beam cannot reset P1's aim.
            Root.SetActive(false);
            Object.Destroy(Root);
        }
    }

    private static readonly Dictionary<PlayerJG, LaserProxy> laserOwners = new();
    private static LaserProxy?[]? hostLasers;
    private static LaserProxy? laserContact;
    private static GameObject? laserStaging;

#if THOIFNET_TEST
    private static int laserContacts;
    internal static (int Active, int Proxies, int Contacts, float Credit) LaserDiagnostics =>
        (pose.Lasers.Count, laserOwners.Count, laserContacts, directCredit.Total);

    [HarmonyPatch(typeof(PlayerJG), nameof(PlayerJG.OnTriggerStay2D))]
    private static class LaserContactProbe
    {
        private static void Prefix(PlayerJG __instance, Collider2D __0)
        {
            if (laserOwners.ContainsKey(__instance) && !RemoteDead &&
                (__0.CompareTag("BossCore") || __0.CompareTag("EnemyClone") || __0.CompareTag("EnemyClone1")))
                ++laserContacts;
        }
    }
#endif

    private static void PresentLasers()
    {
        int count = RemoteDead || EncounterFlow.Frozen ? 0 : pose.Lasers.Count;
        if (count == 0 && laserOwners.Count == 0) return;
        // The live P1 may have disabled its colliders and renderers on death.
        // Clone the pristine prefab, never P1's live duration object.
        var sources = EquipmentVisuals.PlayerLasers;
        if (hostLasers != null && hostLasers.Length != sources.Length) ClearLasers();
        var proxies = hostLasers ??= new LaserProxy?[sources.Length];
        var offset = MotionOffset((float)(Time.realtimeSinceStartupAsDouble - receivedAt));
        int next = 0;
        for (int i = 0; i < sources.Length; ++i)
        {
            var proxy = proxies[i];
            var source = sources[i];
            if (proxy != null && (!proxy.Root || !proxy.Beam || !source || proxy.Source != source))
            {
                proxy.Retire();
                // A destroyed Unity beam still holds the managed dictionary key.
                laserOwners.Remove(proxy.Beam!);
                proxies[i] = proxy = null;
            }
            if (next >= count || pose.Lasers.Active![next].Emitter != i)
            {
                if (proxy != null && proxy.Root && proxy.Root.activeSelf) proxy.Root.SetActive(false);
                continue;
            }
            var sample = pose.Lasers.Active![next++];
            if (!source) continue;
            if (proxy == null)
            {
                var prefab = source.AllShow ? source.BigLaserData.Duration : source.Prefab;
                if (!prefab || !prefab.GetComponentInChildren<PlayerJG>(true)) continue;
                // Register before the first OnEnable. A remote beam must never
                // increment the native active count or reset P1's aim timer.
                if (!laserStaging)
                {
                    laserStaging = new GameObject("P2 laser staging");
                    laserStaging.SetActive(false);
                }
                proxies[i] = proxy = new LaserProxy(sample.Emitter, source, prefab, laserStaging!.transform);
            }
            var at = new Vector3(sample.PosX + offset.x, sample.PosY + offset.y, 0);
            float angle = pose.Lasers.Angle - 180 + (source.AllShow ? 0 : source.Offset);
            proxy.Root.transform.SetPositionAndRotation(at, Quaternion.Euler(0, 0, angle));
            if (!proxy.Root.activeSelf) proxy.Root.SetActive(true);
        }
    }

    private static void ClearLasers()
    {
#if THOIFNET_TEST
        laserContacts = 0;
        ResetLaserClipDiagnostics();
#endif
        foreach (var proxy in laserOwners.Values) proxy.Retire();
        laserOwners.Clear();
        laserReplies.Clear();
        if (laserStaging) Object.Destroy(laserStaging);
        laserStaging = null;
        laserSources = null;
        localLasers = null;
        hostLasers = null;
        laserContact = null;
    }

    // The guest has its own PlayerJG. Echo its pose time, not the host clock,
    // so a late packet cannot clip a new burst from the same emitter.
    internal static float? LaserReplyTime => hostLasers != null && pose.Lasers.Count > 0 &&
        Fighting && !RemoteDead && !Plugin.Instance.Paused && !EncounterFlow.Frozen ? pose.SampleTime : null;

    internal static bool WriteLaserReplies(NetDataWriter packet)
    {
        int start = packet.Length;
        // At most 16 emitters, 24 bytes each including a hit point.
        for (int n = 0; n < pose.Lasers.Count; ++n)
        {
            byte emitter = pose.Lasers.Active![n].Emitter;
            if (hostLasers == null || emitter >= hostLasers.Length || hostLasers[emitter] is not { } proxy ||
                !proxy.Beam || !proxy.Beam.isActiveAndEnabled || proxy.Clip.Pose.Flags == 0 ||
                proxy.SampleTime != pose.SampleTime) continue;
            packet.Put(0u); // Real replicated entities start at 1.
            packet.Put((ushort)emitter);
            Protocol.WriteBeam(packet, proxy.Clip);
        }
        return packet.Length != start;
    }

    internal static void ReceiveLaserReply(ushort emitter, uint sequence, float sampleTime, in BeamState clip)
    {
        if (!HeroDualCombatBridge.GuestLocalCombatActive || !Fighting || life!.GuestDead ||
            localLasers == null || emitter >= localLasers.Length || localLasers[emitter] is not { } beam ||
            !beam || !beam.isActiveAndEnabled || !laserReplies.TryGetValue(beam, out var reply)) return;
        if (clip.Pose.Flags != 16 || clip.Phase is not (0 or 4) ||
            sampleTime < reply.Opened || sampleTime < reply.SampleTime || sampleTime > Time.realtimeSinceStartup ||
            reply.Clip.Pose.Flags != 0 && !Protocol.Newer(sequence, reply.Sequence)) return;
        reply.Sequence = sequence;
        reply.SampleTime = sampleTime;
        reply.Clip = clip;
        laserReplies[beam] = reply;
    }

    // Both native beams create their own endpoint effects. Don't also register
    // the detached proxy's effect for replication. P1's own beam is unrelated.
    internal static bool ProxyLaserHitEffect(GameObject prefab) =>
        laserContact is { } proxy && proxy.Beam && proxy.Beam.HitEffectPrefab == prefab;

    [HarmonyPatch(typeof(PlayerJG), "FindHitPoint")]
    private static class LaserVisualRay
    {
        private static void Postfix(PlayerJG __instance, Vector2 origin, Vector2 direction,
            bool includeEliminator, float distance, ref Vector3 hitPoint, ref bool __result)
        {
            // Only AdjustScale includes eliminators. Never modify the damage ray.
            if (!includeEliminator) return;
            if (laserContact is { } proxy && proxy.Beam == __instance)
            {
                proxy.SampleTime = pose.SampleTime;
                proxy.Clip = new BeamState { Pose = Protocol.DefaultPose };
                proxy.Clip.Pose.Flags = 16;
                proxy.Clip.Pose.X = origin.x;
                proxy.Clip.Pose.Y = origin.y;
                if (__result)
                {
                    proxy.Clip.Phase = 4;
                    proxy.Clip.HitX = hitPoint.x;
                    proxy.Clip.HitY = hitPoint.y;
                }
            }
            else
            {
                if (!laserReplies.TryGetValue(__instance, out var reply) || reply.Clip.Pose.Flags == 0 ||
                    !Fighting || !HeroDualCombatBridge.GuestLocalCombatActive || life!.GuestDead ||
                    Time.realtimeSinceStartup - reply.SampleTime > PoseTimeout) return;
                var clip = reply.Clip;
                if (clip.Phase == 0)
                {
                    __result = false;
                    hitPoint = default;
                }
                else
                {
                    // Project the endpoint onto the current ray. After a sharp
                    // turn let the native beam run until the host sees the turn.
                    var end = new Vector2(clip.HitX, clip.HitY);
                    var ray = end - new Vector2(clip.Pose.X, clip.Pose.Y);
                    float along = Vector2.Dot(end - origin, direction);
                    if (Vector2.Dot(ray, direction) < .98f * ray.magnitude || !(along >= 0 && along <= distance)) return;
                    hitPoint = origin + direction * along;
                    __result = true;
                }
            }
#if THOIFNET_TEST
            ObserveLaserClip(__instance, __result, origin, hitPoint);
#endif
        }
    }

    [HarmonyPatch(typeof(PlayerJG), "OnEnable")]
    private static class LaserEnabled
    {
        private static bool Prefix(PlayerJG __instance) => !laserOwners.ContainsKey(__instance);
    }

    [HarmonyPatch(typeof(PlayerJG), "Start")]
    private static class LaserStarted
    {
        private static void Postfix(PlayerJG __instance, ref PlayerLaserEmitter ____emitter, ref float ___Offset)
        {
            if (!laserOwners.TryGetValue(__instance, out var proxy) || !proxy.Source) return;
            // Start normally obtains both from GetComponentInParent. The proxy
            // must remain detached so P1 going down cannot hide P2's laser.
            ____emitter = proxy.Source;
            ___Offset = proxy.Source.Offset;
        }
    }

    [HarmonyPatch(typeof(PlayerJG), "OnDisable")]
    private static class LaserDisabled
    {
        private static readonly Action<PlayerJG> DestroyHitEffect =
            AccessTools.MethodDelegate<Action<PlayerJG>>(AccessTools.Method(typeof(PlayerJG), "DestroyHitEffect"));

        private static bool Prefix(PlayerJG __instance)
        {
#if THOIFNET_TEST
            clippedLasers.Remove(__instance);
#endif
            laserReplies.Remove(__instance);
            if (!laserOwners.TryGetValue(__instance, out var proxy)) return true;
            proxy.Clip = default;
            DestroyHitEffect(__instance);
            return false;
        }
    }

    // Preserve native raycasts, shields, clone handling, damage intervals and
    // status effects. Only the host runs contacts, with P2's aim and rates.
    [HarmonyPatch]
    private static class LaserScope
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(PlayerJG), "Update");
            yield return AccessTools.Method(typeof(PlayerJG), nameof(PlayerJG.OnTriggerStay2D));
        }

        private struct Saved
        {
            internal LaserProxy? Previous;
            internal PeerDirectAttack? PreviousAttack;
            internal PlayerShoot? Shoot;
            internal float Angle, Follow;
        }

        private static bool Prefix(PlayerJG __instance, MethodBase __originalMethod, out Saved __state)
        {
            __state = new Saved { Previous = laserContact, PreviousAttack = directAttack };
            if (!CoopSession.Host && HeroDualCombatBridge.DualActive)
                return __originalMethod.Name != nameof(PlayerJG.OnTriggerStay2D);
            if (!laserOwners.TryGetValue(__instance, out var proxy)) return true;
            if (!Fighting || RemoteDead || Plugin.Instance.Paused || EncounterFlow.Frozen ||
                !proxy.Source || !__instance.isActiveAndEnabled || !Player.Instance ||
                !pose.Lasers.TryGet(proxy.Emitter, out var beam)) return false;
            var shoot = Player.Instance.PlayerShoot;
            if (!shoot) return false;
            __state.Shoot = shoot;
            __state.Angle = shoot.m_ShootAngle;
            __state.Follow = shoot.ShootDataSetting.ShootAngleFollowSpeed;
            laserContact = proxy;
            directAttack = new PeerDirectAttack(proxy.Beam.DamageType, pose.Lasers.DamageRate, beam.TypeRate);
            shoot.m_ShootAngle = pose.Lasers.Angle;
            return true;
        }

        private static Exception? Finalizer(Exception? __exception, Saved __state)
        {
            laserContact = __state.Previous;
            directAttack = __state.PreviousAttack;
            if (__state.Shoot != null)
            {
                __state.Shoot.m_ShootAngle = __state.Angle;
                __state.Shoot.ShootDataSetting.ShootAngleFollowSpeed = __state.Follow;
            }
            return __exception;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.ShootIntervalRate), MethodType.Getter)]
    private static class LaserInterval
    {
        private static void Postfix(ref float __result)
        {
            if (laserContact != null) __result = pose.Lasers.IntervalRate;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.IcelaserDamageRate), MethodType.Getter)]
    private static class LaserIceRate
    {
        private static void Postfix(ref float __result)
        {
            if (laserContact != null) __result = pose.Lasers.IceRate;
        }
    }

    [HarmonyPatch(typeof(Player), nameof(Player.PlayerBulletScaleRate), MethodType.Getter)]
    private static class LaserScale
    {
        private static void Postfix(ref float __result)
        {
            if (laserContact != null) __result = pose.Lasers.Scale;
        }
    }
}
