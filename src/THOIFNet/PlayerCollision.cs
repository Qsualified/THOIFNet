using System.Collections.Generic;
using UnityEngine;

namespace THOIFNet;

// Two native Players share layer 11 and the original game never needed to separate them,
// so the physics engine treats both as solid bodies. While either player is dashing or
// flying, their collider pairs are made to ignore each other so one can pass through the
// other; everything else (boss, bullets, terrain, platforms) keeps colliding normally.
//
// The sprint/fly decision is made by the caller: Player.CurrentState and Player.StateDic are
// static and only valid inside an ActorContexts scope, so CoopSession.Update reads them while
// it already has each actor entered. This class only owns the collider pairing.
internal static class PlayerCollision
{
    private static readonly List<(Collider2D A, Collider2D B)> ignored = new List<(Collider2D, Collider2D)>();
    private static readonly List<Collider2D> left=new(),right=new();
    private static readonly HashSet<Collider2D> liveLeft=new(),liveRight=new();
    private static readonly HashSet<(Collider2D,Collider2D)> seen=new();
    private static bool passingThrough;
    internal static bool PassingThrough => passingThrough;

    // Re-applied every frame while active: colliders can be disabled, re-enabled or replaced
    // mid-sprint (Spine and state transitions), and a stale IgnoreCollision would silently stop
    // working. Restore() is a no-op when nothing was ignored, so this stays cheap.
    internal static void Set(bool passThrough, CoopActor first, CoopActor second)
    {
        if (!passThrough) { if (passingThrough) Restore(); return; }
        if (first.Root == null || second.Root == null) { Restore(); return; }
        first.Root.GetComponentsInChildren(true,left);
        second.Root.GetComponentsInChildren(true,right);
        if (passingThrough && PairsStillValid()) return;
        RestorePairs();
        foreach (var a in left)
            foreach (var b in right)
            {
                if (a == null || b == null || !a.enabled || !b.enabled) continue;
                Physics2D.IgnoreCollision(a, b, true);
                ignored.Add((a, b));
            }
        passingThrough = true;
    }

    // A recorded pair is only trustworthy while both colliders are alive and enabled and the live
    // set is still exactly the recorded one. Comparing only the counts was wrong: a form change
    // that swapped colliders one-for-one kept the old pairs "valid", so the new colliders were
    // never told to ignore each other and pass-through silently stopped working.
    private static bool PairsStillValid()
    {
        if (ignored.Count == 0) return false;
        liveLeft.Clear();liveRight.Clear();seen.Clear();
        foreach (var collider in left) if (collider != null && collider.enabled) liveLeft.Add(collider);
        foreach (var collider in right) if (collider != null && collider.enabled) liveRight.Add(collider);
        if (ignored.Count != liveLeft.Count * liveRight.Count) return false;
        foreach (var (a, b) in ignored)
        {
            if (a == null || b == null || !a.enabled || !b.enabled) return false;
            if (!liveLeft.Contains(a) || !liveRight.Contains(b)) return false;
            if (!seen.Add((a, b))) return false;
            if (a.gameObject.activeInHierarchy && b.gameObject.activeInHierarchy && !Physics2D.GetIgnoreCollision(a,b))
                return false;
        }
        return true;
    }

    // Colliders can be destroyed or disabled while the session runs, so every pair is
    // checked before it is restored instead of assuming the original list is still valid.
    internal static void Restore()
    {
        RestorePairs();
        left.Clear();right.Clear();liveLeft.Clear();liveRight.Clear();seen.Clear();
        passingThrough = false;
    }

    private static void RestorePairs()
    {
        foreach (var (a, b) in ignored)
            if (a != null && b != null) Physics2D.IgnoreCollision(a, b, false);
        ignored.Clear();
    }

}
