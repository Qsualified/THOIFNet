#if THOIFNET_TEST
using System;
using System.Collections.Generic;
using System.Linq;
using UnityEngine;
using Object = UnityEngine.Object;

namespace THOIFNet;

internal static partial class HeroDualCombatSync
{
    internal static Transform? DisplayedFireCircle => fireCircle;
    internal static (byte Angle, byte Scale, byte Mask) FireObservation => (pose.CircleAngle, pose.CircleScale, pose.CircleMask);
}

internal static class HeroEffectsObservationTest
{
    private static string Position(Transform t) => $"({t.position.x:F2},{t.position.y:F2})";

    private static bool Visible(Renderer renderer) =>
        renderer && renderer.enabled && !renderer.forceRenderingOff && renderer.gameObject.activeInHierarchy &&
        renderer.sharedMaterial && Mathf.Abs(renderer.transform.lossyScale.x * renderer.transform.lossyScale.y) > .000001f &&
        (renderer is not SpriteRenderer sprite || sprite.sprite && sprite.color.a > 0) &&
        (renderer is not ParticleSystemRenderer || renderer.GetComponent<ParticleSystem>().particleCount > 0);

    private static string Visual(GameObject root)
    {
        var nodes = root.GetComponentsInChildren<Renderer>(true);
        var active = nodes.FirstOrDefault(Visible);
        var at = (active ?? nodes.FirstOrDefault())?.transform ?? root.transform;
        var parent = at.parent ? at.parent.lossyScale : Vector3.one;
        var scales = $"s={at.lossyScale.x:F2},{at.lossyScale.y:F2} p={parent.x:F2},{parent.y:F2}";
        return $"{Position(at)} {nodes.Count(Visible)}/{nodes.Length} {active?.name ?? "-"} {scales}";
    }

    private static bool OrbName(string name) =>
        name.Contains("玉") || name.Contains("球") || name.Contains("蓝") || name.Contains("灵梦") ||
        name.Contains("轨道") || name.Contains("月") || name.Contains("环绕");

    private static (Transform? Anchor, Transform? Effect) PlayerCircle()
    {
        if (CoopSession.Host) return (HeroDualCombatSync.LiveGuestTarget, HeroDualCombatSync.DisplayedFireCircle);
        var actor = ActorContexts.Primary;
        if (actor is not { Id:2 } || !actor.Player || !actor.Player.PlayerShoot) return default;
        var muzzle = actor.Player.PlayerShoot.ShootDataSetting.FZ;
        return (actor.Player.transform, muzzle && muzzle.transform.childCount > 0 ? muzzle.transform : null);
    }

    internal static bool LiveCircleNearP2()
    {
        var (anchor, fz) = PlayerCircle();
        if (anchor == null || fz == null || fz.childCount == 0 || !fz.gameObject.activeInHierarchy) return false;
        return fz.GetChild(0).GetComponentsInChildren<Renderer>().Any(node => Visible(node) && node.isVisible &&
            Vector2.Distance(anchor.position, node.transform.position) < 2.5f);
    }

    private static string RingRenderer(Renderer node)
    {
        // One entry per renderer in prefab order, including inactive children.
        if (!node.gameObject.activeInHierarchy) return "off";
        if (!node.enabled) return "dis";
        if (!node.sharedMaterial) return "mat";
        if (Mathf.Abs(node.transform.lossyScale.x * node.transform.lossyScale.y) <= .000001f) return "zero";
        if (node is SpriteRenderer sprite && (!sprite.sprite || sprite.color.a <= 0)) return sprite.sprite ? "alpha" : "spr";
        string visible = node.isVisible ? "+" : "-";
        if (node.TryGetComponent<ParticleSystem>(out var effect))
            return visible + (effect.isEmitting ? "e" : effect.isPlaying ? "p" : "s") + effect.particleCount;
        if (node.TryGetComponent<MeshFilter>(out var mesh) && (!mesh.sharedMesh || mesh.sharedMesh.vertexCount == 0))
            return "mesh";
        return visible;
    }

    private static string NodeLabel(Renderer node)
    {
        string asset = node is SpriteRenderer sr && sr.sprite ? sr.sprite.name :
            node.sharedMaterial ? node.sharedMaterial.name : "-";
        var value = $"{node.name}/{asset}:{RingRenderer(node)}";
        if (node.TryGetComponent<ParticleSystem>(out var effect))
        {
            value += $"/{(int)effect.main.simulationSpace}{(int)effect.main.scalingMode}";
            var first = new ParticleSystem.Particle[1];
            if (effect.GetParticles(first, 1) > 0)
                value += "/" + ColorUtility.ToHtmlStringRGBA(first[0].GetCurrentColor(effect));
        }
        var center = node.bounds.center;
        return $"{value}@{center.x:F1},{center.y:F1}x{node.transform.lossyScale.x:F2}";
    }

    private static string BossEffects((uint Id, string Name, GameObject Root)[] tracked)
    {
        if (CoopSession.HeroInFlow is not HeroRun run || !CombatTips.TryHeroLoad(run.BossPath, out _) ||
            CombatTips.HeroPrefab(run.BossPath) is not GameObject prefab) return "no prefab";
        var boss = prefab.GetComponentInChildren<Boss>(true);
        var entry = tracked.FirstOrDefault(item => item.Name == run.BossKey);
        if (!boss || !entry.Root) return "no boss";
        // Replica roots have no Boss script and may stay at the origin. Compare
        // actual renderer branches using the same prefab on both machines.
        var root = entry.Root.transform;
        if (!CoopSession.Host && root.childCount > 0) root = root.GetChild(0);
        var rig = root.GetComponentsInChildren<Spine.Unity.SkeletonAnimation>().FirstOrDefault();
        var center = rig ? rig.transform.position : root.position;
        string Branch(GameObject source)
        {
            if (!source || !source.transform.IsChildOf(prefab.transform) ||
                !WorldReplication.TryCorresponding(source.transform, prefab.transform, root, out var target)) return "-";
            var nodes = target.GetComponentsInChildren<Renderer>(true);
            var active = nodes.Where(n => n.enabled && n.gameObject.activeInHierarchy).ToArray();
            return $"{target.name}:{nodes.Count(Visible)}/{nodes.Length} " +
                string.Join(",", active.OrderByDescending(Visible).Take(4).Select(NodeLabel));
        }
        var near = Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None)
            .Where(node => node.isVisible && Visible(node) && (node.bounds.center - center).sqrMagnitude < 16f &&
                node.bounds.size.x < 6f && node.bounds.size.y < 6f)
            .GroupBy(node => node.sharedMaterial.name)
            .OrderByDescending(group => group.Count()).Take(6)
            .Select(group => $"{group.Count()}*{NodeLabel(group.First())}");
        var hit = boss.ShieldHitEffect ? boss.ShieldHitEffect.name : "";
        return $"#{entry.Id}@{center.x:F1},{center.y:F1} FZ={Branch(boss.FaZhen)} " +
            $"shrink={Branch(boss.ShieldShrink)} break={Branch(boss.ShieldDes)} big={Branch(boss.ShieldBigDes)} " +
            $"hit={tracked.Count(item => item.Name == hit && item.Root.activeInHierarchy)} near=" + string.Join(";", near);
    }

    internal static void Sample(string label)
    {
        var room = NetworkSession.Instance;
        if (room == null) return;
        var (anchor, fz) = PlayerCircle();
        var state = HeroDualCombatSync.FireObservation;
        var circle = "absent";
        if (anchor != null && fz != null && fz.childCount > 0)
        {
            var branch = fz.GetChild(0);
            var nodes = branch.GetComponentsInChildren<Renderer>(true);
            var offsets = nodes.Where(Visible)
                .Select(node => Vector2.Distance(node.transform.position, anchor.position)).ToArray();
            var distance = offsets.Length > 0 ? offsets.Max() : -1f;
            circle = $"scale={branch.localScale.x:F3} {Visual(branch.gameObject)}";
            circle += $" p2={Position(anchor)} root={Position(fz)} maxDist={distance:F2} near={LiveCircleNearP2()}";
            if (label.StartsWith("s1-", StringComparison.Ordinal))
            {
                var indices = Enumerable.Range(0, nodes.Length).Where(i => Visible(nodes[i])).ToArray();
                var mask = indices.Aggregate(0, (bits, i) => bits | (1 << i));
                circle += $" dy={fz.position.y-anchor.position.y:F2} wire={state.Mask:X2} mask={mask:X2} " +
                    string.Join(",", indices.Take(6).Select(i => $"{i}:{NodeLabel(nodes[i])}"));
            }
        }
        var tracked = room.World.EffectAudit.ToArray();
        if (label is "s1-0" or "s1-1" || label.EndsWith("-2", StringComparison.Ordinal))
        {
            Plugin.Log.LogInfo($"206FX {label} host={room.Host} FZ={state.Angle}/{state.Scale} {circle} boss={BossEffects(tracked)}");
            return;
        }
        var groups = tracked.Where(item => item.Root.activeInHierarchy)
            .GroupBy(item => item.Name).OrderByDescending(group => OrbName(group.Key)).Take(10);
        var details = groups.Select(group =>
        {
            var item = group.First();
            return $"{group.Key}*{group.Count()}#{item.Id}{Visual(item.Root)}";
        });
        var text = $"206FX {label} host={room.Host} FZ={state.Angle}/{state.Scale} {circle} tracked={tracked.Length} " +
            string.Join("; ", details);
        var orbs = Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None)
            .Where(node => OrbName(node.name) || node is SpriteRenderer sr && sr.sprite && OrbName(sr.sprite.name))
            .GroupBy(node => node.name).Take(8)
            .Select(group => $"{group.Key} {group.Count(Visible)}/{group.Count()}{Position(group.First().transform)}");
        text += " orbNodes=" + string.Join("; ", orbs);
        if (room.Host)
        {
            var candidates = new List<GameObject>();
            foreach (var ring in Object.FindObjectsByType<SurroundsMgr>(FindObjectsSortMode.None))
                if (ring.Children != null) candidates.AddRange(ring.Children);
            foreach (var point in Object.FindObjectsByType<PatrolParent>(FindObjectsSortMode.None))
                if (point.Child) candidates.Add(point.Child);
            foreach (var patrol in Object.FindObjectsByType<Patrol>(FindObjectsSortMode.None))
                candidates.Add(patrol.gameObject);
            foreach (var orb in Object.FindObjectsByType<YYY>(FindObjectsSortMode.None))
                candidates.Add(orb.gameObject);
            foreach (var orb in Object.FindObjectsByType<FTYYY>(FindObjectsSortMode.None))
                candidates.Add(orb.gameObject);
            var native = candidates.Where(obj => obj && obj.activeInHierarchy).Distinct()
                .GroupBy(obj => obj.name).Take(8).Select(group =>
                {
                    var obj = group.First();
                    var entry = tracked.FirstOrDefault(item => item.Root == obj);
                    var script = obj.GetComponent<Patrol>()?.GetType().Name ?? obj.GetComponent<MonoBehaviour>()?.GetType().Name;
                    return $"{group.Key}*{group.Count()} {script}#{entry.Id}{Visual(obj)}";
                });
            text += " native=" + string.Join("; ", native);
        }
        Plugin.Log.LogInfo(text);
    }
}
#endif
