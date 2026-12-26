using System.Collections.Generic;
using UnityEngine;

namespace THOIFNet;

// Only the two local player bodies pass through each other. Keep triggers,
// projectiles, separate child rigidbodies and the world's layer rules intact.
internal static class PlayerCollision
{
    private static readonly List<(Collider2D A, Collider2D B)> ignored = new();
    private static readonly List<Collider2D> left = new(), right = new();
#if THOIFNET_TEST
    internal static bool PassingThrough
    {
        get
        {
            if (left.Count == 0 || right.Count == 0) return false;
            foreach (var a in left)
                foreach (var b in right)
                    if (!a || !b || !Physics2D.GetIgnoreCollision(a, b)) return false;
            return true;
        }
    }
#endif

    private static void CollectBody(CoopActor actor, List<Collider2D> colliders)
    {
        colliders.Clear();
        if (actor.Dead || !actor.Player) return;
        var body = actor.Player.GetComponent<Rigidbody2D>();
        if (!body || !body.simulated) return;
        body.GetAttachedColliders(colliders);
        for (int i = colliders.Count - 1; i >= 0; i--)
        {
            var collider = colliders[i];
            if (!collider || !collider.isActiveAndEnabled || collider.isTrigger)
                colliders.RemoveAt(i);
        }
    }

    internal static void Refresh()
    {
        var actors = ActorContexts.Actors;
        if (!CoopSession.Host || actors.Count != 2)
        {
            Restore();
            return;
        }
        CollectBody(actors[0], left);
        CollectBody(actors[1], right);
        for (int i = ignored.Count - 1; i >= 0; i--)
        {
            var (a, b) = ignored[i];
            if (a && b && left.Contains(a) && right.Contains(b)) continue;
            if (a && b) Physics2D.IgnoreCollision(a, b, false);
            ignored.RemoveAt(i);
        }

        // Unity can forget a pair when a collider is disabled and re-enabled
        // between updates. Change only missing pairs and restore only our own.
        foreach (var a in left)
            foreach (var b in right)
            {
                if (Physics2D.GetIgnoreCollision(a, b)) continue;
                Physics2D.IgnoreCollision(a, b, true);
                if (!ignored.Contains((a, b))) ignored.Add((a, b));
            }
    }

    internal static void Restore()
    {
        foreach (var (a, b) in ignored)
            if (a && b) Physics2D.IgnoreCollision(a, b, false);
        ignored.Clear();
        left.Clear();
        right.Clear();
    }
}
