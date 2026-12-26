using System;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace THOIFNet;

internal static partial class HeroDualCombatSync
{
    // P2 skips Boss.Start and the scene's performance scripts. Send the actual
    // play area, independently of camera zoom and temporary cinematic framing.
    private static GameObject? hostWalls, guestWalls;
    private static BattleWallMode guestWallMode;
    private static ConveyorManager? guestConveyor;
    private static uint sentWallsForLife;
    private static Vector4 sentBounds;
    private static readonly HeroMovementHitFilter movementHits = new();
    private static uint flightBomb;

    // Reuse PlayerHeart's filtering, including patrols whose alternate
    // collider explicitly accepts dash damage. Never run P1's sprint state.
    private static class ImpactTargets
    {
        internal delegate bool Allows(Collider2D collider, out Patrol? patrol);
        internal static readonly Allows CanHit = AccessTools.MethodDelegate<Allows>(
            AccessTools.Method(typeof(PlayerHeart), "AllowsMovementImpact"));
        internal static readonly Action<Patrol, Vector2, float, float, float, bool, float, DamageType, bool, bool, bool>
            HitPatrol = AccessTools.MethodDelegate<Action<Patrol, Vector2, float, float, float, bool, float, DamageType, bool, bool, bool>>(
                AccessTools.Method(typeof(Patrol), "HitWithDirection"));
    }

    private static void ApplyMovementHit(Collider2D collider, Vector2 center, double now)
    {
        bool flight = pose.StateByte == (byte)State.Fly;
        Component? target;
        if (collider.CompareTag("BossCore"))
            target = collider.GetComponentInParent<Boss>() ?? Boss.Instance;
        else if ((collider.CompareTag("EnemyClone") || collider.CompareTag("EnemyClone1")) &&
            ImpactTargets.CanHit(collider, out var patrol))
            target = patrol ? patrol : collider.GetComponentInParent<BossPart>();
        else return;
        if (!target || !movementHits.Enter(flight ? collider.gameObject.GetInstanceID() : target!.GetInstanceID(),
            now, pose.ImpactCooldown)) return;

        var previous = directAttack;
        directAttack = new PeerDirectAttack(DamageType.Prop, pose.ImpactRate, pose.ImpactPropRate);
        try
        {
            if (flight && pose.FlightBomb)
                Send(NetworkSession.Instance!, new HeroPeerAction { Kind = HeroCombatSyncKind.PeerFlightBomb,
                    Epoch = epoch, LifeSeq = lifeSeq, EffectId = ++flightBomb });
            float angle = Vector2.SignedAngle(Vector2.right, center - (Vector2)collider.transform.position);
            switch (target)
            {
                case Boss boss:
                    BaseSingleTon<BattleManager>.Instance.CurDamageTag = flight ? "冰雪飞行" : "冲刺撞击";
                    boss.Hit(pose.ImpactDamage, 0, angle, true, 0, DamageType.Prop);
                    break;
                case BossPart part:
                    part.Hit(pose.ImpactDamage, 0, angle, true, 0, DamageType.Prop);
                    break;
                case Patrol enemy:
                    ImpactTargets.HitPatrol(enemy, (Vector2)enemy.transform.position - center, pose.ImpactDamage,
                        0, angle, true, 0, DamageType.Prop, false, false, true);
                    break;
            }
        }
        finally { directAttack = previous; }
    }

    internal static void ApplyConveyor(float speed)
    {
        var conveyor = ConveyorManager.Instance;
        if (!conveyor || speed == 0 && !guestConveyor) return;
        conveyor.CurSpeed = speed;
        guestConveyor = speed == 0 ? null : conveyor;
    }

    internal static void SendArenaWalls(NetworkSession room)
    {
        // The guest is prepared before the opening is released. Send the
        // initial walls first on the same ordered stream, then only changes.
        if (!HeroDualCombatBridge.HostSingleP1Active || life == null || epoch != room.Epoch) return;
        var camera = CameraFollow.Instance;
        if (!camera) return;
        var walls = camera.m_TempAirWall;
        bool active = walls && walls.activeInHierarchy;
        var bounds = active ? HeroCamp.Walls : Vector4.zero;
        if (sentWallsForLife == lifeSeq && ReferenceEquals(hostWalls, active ? walls : null) &&
            sentBounds == bounds) return;

        var notice = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerWalls, Epoch = epoch, LifeSeq = lifeSeq };
        if (active)
        {
            var root = walls!.transform;
            var top = root.Find("顶部空气墙");
            var side = root.Find("左侧空气墙");
            notice.WallMode = top && side && (top.localPosition.x != 0 || side.localPosition.y != 0)
                ? BattleWallMode.Centered : BattleWallMode.Origin;
            notice.Top = bounds.x; notice.Bottom = bounds.y;
            notice.Left = bounds.z; notice.Right = bounds.w;
        }
        if (!Send(room, notice)) return;
        hostWalls = active ? walls : null;
        sentBounds = bounds;
        sentWallsForLife = lifeSeq;
    }

    private static void ApplyArenaWalls(in HeroPeerAction action)
    {
        var camera = CameraFollow.Instance;
        if (!camera) return;
        if (action.WallMode == BattleWallMode.Removed)
        {
            ReleaseGuestWalls();
            return;
        }
        var bounds = new Vector4(action.Top, action.Bottom, action.Left, action.Right);
        if (guestWalls && guestWalls == camera.m_TempAirWall && guestWallMode == action.WallMode && bounds == HeroCamp.Walls &&
            guestWalls!.activeInHierarchy) return;
        ReleaseGuestWalls();
        // Native PlaceTempAirWall defers Destroy until the end of this frame.
        // Disable the old camp collider before releasing the player's physics.
        if (camera.m_TempAirWall) camera.m_TempAirWall.SetActive(false);
        guestWallMode = action.WallMode;
        if (action.WallMode == BattleWallMode.Centered)
            guestWalls = AccessTools.MethodDelegate<Func<CameraFollow, Vector4, GameObject>>(
                AccessTools.Method(typeof(CameraFollow), "CreateCenteredTempAirWall"))(camera, bounds);
        else
        {
            EventMgr.ExecuteEvent(EventName.CreateTempAirWall, new object[] { bounds });
            guestWalls = camera.m_TempAirWall;
        }
    }

    private static void ReleaseGuestWalls()
    {
        if (guestWalls)
        {
            guestWalls!.SetActive(false);
            Object.Destroy(guestWalls);
        }
        guestWalls = null;
    }

    private static void ResetArena()
    {
        ReleaseGuestWalls();
        if (guestConveyor) guestConveyor!.CurSpeed = 0;
        guestConveyor = null;
        hostWalls = null;
        sentBounds = default;
        sentWallsForLife = 0;
    }
}
