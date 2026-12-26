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
internal static class HeroDualCombatSync
{
    private static uint epoch, lifeSeq, lastHit, lastShot;
    private static HeroDualLifeState? life;
    private static HeroPeerPosePacket pose;
    private static double receivedAt, nextPose;
    private static bool poseRejected;
    private static CircleCollider2D? core;
    private static SkeletonAnimation? mirror;
    private static SkeletonAnimationIndex? clips;
    private static readonly HeroReviveTracker revive = new();
    private static readonly HeroProxyHitFilter contacts = new();

    private static bool Fighting => life != null && !life.TeamDown && !CoopSession.Starting &&
        !Plugin.Instance.LeavingRoom && CoopSession.HeroInFlow is { Leaving:false, Camp.Phase: CampPhase.Fighting } &&
        NetworkSession.Instance is { Connected:true } room && epoch == room.Epoch;
    private static bool Fresh => pose.LifeSeq != 0 && Time.realtimeSinceStartupAsDouble - receivedAt <= .5;
    internal static bool RemoteDead => !Fresh || pose.Dead;
    internal static Vector3? Anchor => Fresh ? new Vector3(pose.PosX, pose.PosY, 0) : null;
    internal static Transform? Survivor => Fighting && life!.HostDead && !RemoteDead && mirror ? mirror!.transform : null;
    internal static PlayerHud RemoteHud => new() {
        Hp = pose.Hp, MaxHp = pose.MaxHp, Level = pose.Level, Fragments = pose.Fragments, Coins = pose.Coins,
        Dead = RemoteDead, Q = pose.LifeSeq == 0 ? -1 : pose.Q, E = pose.LifeSeq == 0 ? -1 : pose.E,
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

    internal static void Prepared(Player player)
    {
        core = player.GetComponentsInChildren<CircleCollider2D>(true).FirstOrDefault(c => c.CompareTag("PlayerCore"));
        if (!core && ActorContexts.Primary is { Id:2 } actor)
            core = actor.Root.GetComponentsInChildren<CircleCollider2D>(true).FirstOrDefault(c => c.CompareTag("PlayerCore"));
        nextPose = 0;
    }

    internal static void Reset()
    {
        life = null;
        epoch = lifeSeq = 0;
        core = null;
        nextPose = receivedAt = 0;
        poseRejected = false;
        clips = null;
        ClearLife();
        if (mirror)
        {
            DG.Tweening.DOTween.Kill(mirror!.transform, false);
            Object.Destroy(mirror.gameObject);
        }
        mirror = null;
    }

    private static void ClearLife()
    {
        pose = default;
        lastHit = lastShot = 0;
        contacts.Reset();
        revive.Reset();
        var bullets = hostPeerShots.Values.Concat(guestLocalShots.Values).Concat(pendingShots).ToArray();
        pendingShots.Clear();
        hostPeerShots.Clear();
        guestLocalShots.Clear();
        foreach (var shot in bullets) shot.Recycle();
    }

    internal static void Tick(NetworkSession room, HeroRun run)
    {
        if (life == null) return;
        if (run.Camp.Phase is CampPhase.Rewards or CampPhase.Terminal || life.TeamDown)
        {
            Reset();
            return;
        }
        if (!room.Host)
        {
            if (HeroDualCombatBridge.GuestLocalCombatActive && ActorContexts.Primary is { Id:2 } actor &&
                actor.Player && actor.Initialized)
            {
                SendPose(room, actor);
                if (Fighting) SendShots(room, actor);
            }
            return;
        }
        if (!Fighting || !HeroDualCombatBridge.HostSingleP1Active || ActorContexts.Primary is not { } host || !host.Player)
        {
            revive.Reset();
            return;
        }
        Present();
        // A death pose and its reliable result can arrive in either order.
        // Retire the submitted result before advancing the life sequence.
        bool allyAlive = host.Dead ? Fresh && !life.GuestDead :
            !life.HostDead && HeroDualCombatBridge.DownedGuestSubmitted;
        if (!revive.Tick(Time.unscaledDeltaTime, Plugin.Instance.Paused, fighting:true,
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
        CoopSession.RestoreActor(actor); // Hero revival restores one HP and two seconds of immunity.
        using (actor.Enter())
        {
            Player.Rigidbody2D.position = at;
            actor.Player.transform.position = new Vector3(at.x, at.y, actor.Player.transform.position.z);
        }
    }

    internal static void PushDeath()
    {
        if (life != null && NetworkSession.Instance is { Connected:true } room && room.Epoch == epoch &&
            ActorContexts.Primary is { Id:2 } actor)
            SendPose(room, actor);
    }

    private static void SendPose(NetworkSession room, CoopActor actor)
    {
        double now = Time.realtimeSinceStartupAsDouble;
        using var scope = actor.Enter();
        var p = actor.Player;
        var state = (byte)(Player.CurrentState?.State ?? State.None);
        if (!actor.Dead) life!.ObserveGuestAlive();
        if (now < nextPose && (poseRejected || pose.Dead == actor.Dead && pose.StateByte == state &&
            pose.Invincible == p.Invincible)) return;
        nextPose = now + 1.0 / 60;
        if (!core) return;
        var position = p.transform.position;
        var rig = Player.Spine.Anim;
        var track = rig.AnimationState.GetCurrent(0);
        var velocity = Player.Rigidbody2D.linearVelocity;
        var center = WorldCenter(core!);
        clips ??= SkeletonAnimationIndex.For(rig.Skeleton.Data);
        ushort clip = 0;
        if (track != null) clips.TryGetValue(track.Animation.Name, out clip);
        var spell = SpellChange.Instance;
        var sample = new HeroPeerPosePacket {
            Epoch = epoch, LifeSeq = lifeSeq, PosX = position.x, PosY = position.y,
            VelX = velocity.x, VelY = velocity.y, CoreX = center.x, CoreY = center.y,
            CoreRadius = WorldRadius(core!), FacingRight = rig.Skeleton.ScaleX >= 0,
            ClipIndex = clip, ClipTime = track?.TrackTime ?? 0, ClipLoop = track?.Loop ?? false,
            Hp = actor.Dead ? 0 : p.CurHP, MaxHp = p.MaxHP, Level = p.CurLevel,
            Fragments = p.SnowflakeFragment, Coins = actor.Data.CoinInner, Q = actor.Data.Q, E = actor.Data.E,
            QTimes = spell ? spell.QTimes : 0, ETimes = spell ? spell.ETimes : 0,
            Invincible = p.Invincible, InvincibleTime = Mathf.Max(0, Mathf.Max(p.InvincibleTime, p.SpecialInvincibleTime)),
            Dead = actor.Dead, StateByte = state
        };
        poseRejected = !HeroCombatSyncCodec.IsValid(sample);
        if (poseRejected) return;
        HeroCombatSyncCodec.WritePose(room.BeginMessage(Message.HeroCombatPose), sample);
        if (room.SendLatestWritten(Message.HeroCombatPose)) pose = sample;
    }

    private static void Present()
    {
        if (RemoteDead)
        {
            if (mirror) mirror!.gameObject.SetActive(false);
            return;
        }
        var at = new Vector3(pose.PosX, pose.PosY, 0);
        if (!mirror)
        {
            var rig = Player.Spine.Anim;
            mirror = SkeletonAnimation.NewSkeletonAnimationGameObject(rig.skeletonDataAsset);
            mirror.name = "Hero P2 mirror";
            mirror.timeScale = 0;
            mirror.Skeleton.SetSkin(rig.Skeleton.Skin);
            mirror.Skeleton.SetSlotsToSetupPose();
            mirror.transform.localScale = rig.transform.lossyScale;
            mirror.transform.position = at;
            mirror.gameObject.layer = rig.gameObject.layer;
            var source = rig.GetComponent<MeshRenderer>();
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
        mirror.Skeleton.ScaleX = pose.FacingRight ? 1 : -1;
        if (pose.ClipIndex == 0 || pose.ClipIndex > clips!.Count) return;
        var clip = clips[pose.ClipIndex];
        var track = mirror.AnimationState.GetCurrent(0);
        if (track?.Animation.Name != clip || track.Loop != pose.ClipLoop)
            track = mirror.AnimationState.SetAnimation(0, clip, pose.ClipLoop);
        track.TrackTime = pose.ClipTime;
        mirror.Update(0);
    }

    private static bool Send(NetworkSession room, HeroPeerAction a)
    {
        if (!room.Connected || room.Epoch != a.Epoch || !HeroCombatSyncCodec.IsValid(a)) return false;
        HeroCombatSyncCodec.Write(room.BeginMessage(Message.HeroCombatSync), a);
        room.SendWritten(Message.HeroCombatSync);
        return true;
    }

    internal static void Receive(NetworkSession room, Message type, NetDataReader reader)
    {
        if (type == Message.HeroCombatPose)
        {
            if (!HeroCombatSyncCodec.ReadPose(reader, epoch, lifeSeq, out var sample) || !room.Host ||
                room.Epoch != epoch || life == null || life.TeamDown) return;
            if (!sample.Dead && life.GuestDead)
            {
                if (HeroDualCombatBridge.DownedGuestSubmitted) return;
                life.ObserveGuestAlive();
                revive.Reset();
            }
            pose = sample;
            receivedAt = Time.realtimeSinceStartupAsDouble;
            if (sample.Dead && !life.GuestDead && CoopSession.HeroInFlow is HeroRun run)
                HeroDualCombatBridge.RecordDeath(run, host:false);
            return;
        }
        if (!HeroCombatSyncCodec.Read(reader, epoch, lifeSeq, out var a) || !Fighting) return;
        if (room.Host)
        {
            if (a.Kind == HeroCombatSyncKind.PeerShot && HeroDualCombatBridge.HostSingleP1Active)
                SpawnProxy(room, a);
            return;
        }
        if (ActorContexts.Primary is not { Id:2 } actor ||
            !HeroDualCombatBridge.GuestLocalCombatActive && a.Kind != HeroCombatSyncKind.PeerRevive) return;
        switch (a.Kind)
        {
            case HeroCombatSyncKind.PeerHit:
                if (a.HitId <= lastHit || actor.Dead) return;
                lastHit = a.HitId;
                using (actor.Enter())
                {
                    if (actor.Player.Invincible || Player.CurrentState?.State != State.Normal) return;
                    if (a.InstantKill) actor.Player.DieFun(null, hitEffect:true);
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
                if (!guestLocalShots.TryGetValue(a.ShotId, out var hit)) return;
                float delta = hit.Credit.Receive(a.Exp);
                if (delta == 0) return;
                using (actor.Enter())
                {
                    actor.Player.CurExp += delta;
                    actor.Player.增加氛围(delta);
                }
                break;
            case HeroCombatSyncKind.PeerShotEnd:
                if (guestLocalShots.Remove(a.ShotId, out var shot)) shot.Recycle();
                break;
        }
    }

    [HarmonyPatch(typeof(Plugin), "FixedUpdate")]
    private static class CheckGuestContacts
    {
        private static void Postfix()
        {
            if (!Fighting || !HeroDualCombatBridge.HostSingleP1Active || RemoteDead || Plugin.Instance.Paused) return;
            float age = (float)(Time.realtimeSinceStartupAsDouble - receivedAt);
            var center = new Vector2(pose.CoreX, pose.CoreY) + new Vector2(pose.VelX, pose.VelY) * Mathf.Clamp(age, 0, .25f);
            double now = Time.timeAsDouble;
            contacts.BeginStep(now, pose.Invincible, pose.InvincibleTime - age);
            if (pose.StateByte != (byte)State.Normal) return;
            foreach (var collider in Physics2D.OverlapCircleAll(center, pose.CoreRadius))
            {
                if (!collider || !collider.isActiveAndEnabled) continue;
                var bullet = ProjectileOwners.FindBullet(collider);
                bool instant = collider.CompareTag("秒杀");
                int amount = 1;
                Patrol? ram = null;
                if (bullet)
                {
                    if (!bullet!.isFromEnemy || !bullet.CanInteraction || !bullet.CanHitTarget || bullet.isDestoryed) continue;
                    amount = Mathf.Max(1, Mathf.CeilToInt(bullet.Damage));
                }
                else if (!instant && !Contact(collider, out amount, out ram)) continue;
                if (!contacts.Enter(collider.GetInstanceID(), bullet ? bullet!.LifecycleVersion : 0, now)) continue;
                Send(NetworkSession.Instance!, new HeroPeerAction { Kind = HeroCombatSyncKind.PeerHit,
                    Epoch = epoch, LifeSeq = lifeSeq, HitId = ++lastHit, Amount = amount, InstantKill = instant });
                if (bullet && bullet!.CanBeBlockByPlayer) AssetUtil.Recycle(bullet);
                if (ram) ram!.Hit(9999f);
            }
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
    }

    private sealed class Shot
    {
        internal readonly Bullet Bullet;
        internal readonly uint Lifetime;
        internal uint Id;
        internal float Rate;
        internal Vector2 Origin;
        internal float Angle;
        internal HeroShotCredit Credit;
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
    private static readonly Dictionary<uint, Shot> guestLocalShots = new();
    private static readonly Dictionary<Bullet, Shot> hostPeerShots = new();
    private static Shot? contact;
    internal static bool PeerContact => contact != null;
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

    private static void SpawnProxy(NetworkSession room, HeroPeerAction a)
    {
        if (a.ShotId <= lastShot) return;
        lastShot = a.ShotId;
        var type = (EnumBullet)a.BulletType;
        var at = new Vector2(a.PosX, a.PosY);
        if (RemoteDead || Vector2.Distance(at, new Vector2(pose.PosX, pose.PosY)) > 20 ||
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
            hostPeerShots.Add(bullet, new Shot(bullet) { Id = a.ShotId, Rate = a.DamageRate });
            bullet.BulletType = type;
            bullet.isFromEnemy = false;
            bullet.持有者 = mirror!.name;
            bullet.临时伤害倍率 = 1;
            bullet.DamageType = DamageType.Normal;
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

    internal static void Credit(float amount)
    {
        if (contact is not Shot shot || !Fighting) return;
        var credit = shot.Credit;
        if (!credit.Add(amount)) return;
        if (Send(NetworkSession.Instance!, new HeroPeerAction { Kind = HeroCombatSyncKind.PeerCredit,
            Epoch = epoch, LifeSeq = lifeSeq, ShotId = shot.Id, Exp = credit.Total }))
            shot.Credit = credit;
    }

    // Native code checks affectedBySpeedRate before reading this multiplier.
    // Keep that branch and leave P1 shots alone. P2 already supplied effective
    // speed, so the host uses unit rate for both movement and initial damping.
    [HarmonyPatch]
    private static class ProxySpeed
    {
        private static bool Prepare() => HeroDualCombatBridge.Enabled;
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

    [HarmonyPatch(typeof(Player), nameof(Player.DamageRate), MethodType.Getter)]
    private static class PeerDamage
    {
        private static void Postfix(ref float __result)
        {
            if (contact != null) __result = contact.Rate;
        }
    }
}
