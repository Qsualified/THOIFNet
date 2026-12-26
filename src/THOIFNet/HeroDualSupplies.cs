using System;
using System.Collections.Generic;
using System.Reflection;
using HarmonyLib;
using UnityEngine;
using Object = UnityEngine.Object;

namespace THOIFNet;

internal static partial class HeroDualCombatSync
{
    private const string Supply = "物资预制体";
    private const string SupplyTool = Supply + "/Reward";
    private static readonly HashSet<GameObject> supplies = new();
    private static readonly Dictionary<Reward, int> rewards = new();
    private static readonly Dictionary<Collider2D, Reward> rewardColliders = new();
    private static readonly Dictionary<uint, Reward> pendingPickups = new();
    private static readonly Dictionary<Collider2D, PeerDirectAttack> supplyHits = new();
    private static readonly AccessTools.FieldRef<Reward, bool> rewardEnabled =
        AccessTools.FieldRefAccess<Reward, bool>("m_Enable");
    private static readonly Func<Reward, object[], object> DesReward =
        AccessTools.MethodDelegate<Func<Reward, object[], object>>(AccessTools.Method(typeof(Reward), "Des"));
    private static GameObject? supplyToolPrefab;
    private static uint lastPickup;

    // AA1 runs inside the native cast. Leave cost, cooldown and Diary rolls on
    // the casting peer. The host alone creates WuZi and runs RewardTool's RNG.
    internal static void CastSupply()
    {
        if (!Fighting || ActorContexts.Primary is not { Dead:false } || !Player.Heart) return;
        float x = Player.Heart.position.x;
        if (CoopSession.Host) SpawnSupply(x);
        else
        {
            SendEffect(new HeroPeerAction {
                Kind = HeroCombatSyncKind.PeerSupply, PosX = x,
                DamageRate = Player.Instance.DamageRate,
                TypeRate = ToolFun.GetDamageRate(DamageType.SpellCard),
                NormalRate = ToolFun.GetDamageRate(DamageType.Normal),
                PropRate = ToolFun.GetDamageRate(DamageType.Prop)
            });
        }
    }

    // BossHeart, BossPart and Patrol use the PlayerAttack collider's name to
    // choose the multiplier. Damage and hit intervals still come from the host.
    private static DamageType SupplyDamageType(Collider2D collider)
    {
        string name = collider.gameObject.name;
        if (name.StartsWith("符卡-", StringComparison.Ordinal)) return DamageType.SpellCard;
        if (name.StartsWith("道具-", StringComparison.Ordinal)) return DamageType.Prop;
        if (name.StartsWith("独立-", StringComparison.Ordinal)) return DamageType.None;
        return DamageType.Normal;
    }

    private static void SpawnSupply(float x, HeroPeerAction? guest = null)
    {
        var prefab = EquipmentVisuals.Prefab(Supply);
        supplyToolPrefab = prefab.GetComponent<WuZi>().RewardTool;
        var root = Object.Instantiate(prefab);
        root.transform.position = new Vector3(x, prefab.transform.position.y, 0);
        var colliders = TrackShared(root, Supply);
        if (guest is not HeroPeerAction cast) return;
        foreach (var collider in colliders)
        {
            if (!collider.CompareTag("PlayerAttack")) continue;
            var type = SupplyDamageType(collider);
            float rate = type switch {
                DamageType.Normal => cast.NormalRate,
                DamageType.Prop => cast.PropRate,
                DamageType.None => 1f,
                _ => cast.TypeRate
            };
            supplyHits[collider] = new PeerDirectAttack(type, cast.DamageRate, rate);
        }
    }

    internal readonly struct SupplyImpact : IDisposable
    {
        private readonly PeerDirectAttack? previous;
        internal readonly bool Active;

        internal SupplyImpact(Collider2D collider)
        {
            previous = directAttack;
            Active = supplyHits.TryGetValue(collider, out var hit);
            if (Active) directAttack = hit;
        }

        public void Dispose()
        {
            if (Active) directAttack = previous;
        }
    }

    private static void ClearSupplyHits()
    {
        // Retain shared pickups across revival, not damage from the old life.
        foreach (var collider in supplyHits.Keys)
            if (collider) collider.enabled = false;
        supplyHits.Clear();
    }

    // A supply is not owned by P1. Binding its coroutine or tool to the only
    // local Player would cancel the roll when P1 is down and P2 is still alive.
    private static Collider2D[] TrackShared(GameObject root, string key)
    {
        supplies.Add(root);
        var lifetime = root.AddComponent<EquipmentLifetime>();
        lifetime.Key = key;
        lifetime.SupplyColliders = key == SupplyTool ? Array.Empty<Collider2D>() : root.GetComponentsInChildren<Collider2D>(true);
        NetworkSession.Instance!.World.SpawnEquipment(root, key);
        return lifetime.SupplyColliders;
    }

    internal static void ReleaseSupply(GameObject root, Collider2D[] colliders)
    {
        if (!supplies.Remove(root)) return;
        foreach (var collider in colliders)
        {
            supplyHits.Remove(collider);
            rewardColliders.Remove(collider);
        }
    }

    internal static bool TrackSupplyTool(GameObject prefab, GameObject clone)
    {
        if (!ReferenceEquals(prefab, supplyToolPrefab)) return false;
        TrackShared(clone, SupplyTool);
        return true;
    }

    [HarmonyPatch(typeof(RewardTool), nameof(RewardTool.CreateRewardGo))]
    private static class RolledReward
    {
        private static bool Prefix(RewardTool __instance, string __0)
        {
            if (supplies.Count == 0 || !supplies.Contains(__instance.gameObject)) return true;
            if (!Fighting) return false;
            // Keep the exact native roll. All its assets are already resident,
            // so no async continuation can create an item in a later attempt.
            foreach (int id in __instance.RewardCfgIds)
            {
                var row = BaseSingleTon<ConfigManager>.Instance.cfgReward[id];
                if (__0 != row.effect + "|" + row.prefab) continue;
                var root = Object.Instantiate(EquipmentVisuals.Prefab(row.prefab));
                root.transform.position = __instance.transform.position;
                var reward = root.GetComponent<Reward>();
                reward.Effect = row.effect;
                rewards.Add(reward, id);
                foreach (var collider in TrackShared(root, row.prefab))
                    rewardColliders[collider] = reward;
                break;
            }
            return false;
        }
    }

    // Native P1 trigger and P2's mirrored core compete for the same reward.
    // m_Enable also protects the rest of this physics step before Destroy runs.
    [HarmonyPatch(typeof(Reward), "Eat")]
    private static class HostPickup
    {
        private static bool Prefix(Reward __instance, bool ___m_Enable)
        {
            if (!rewards.ContainsKey(__instance)) return true;
            return ___m_Enable && Fighting && !life!.HostDead && rewards.Remove(__instance);
        }
    }

    [HarmonyPatch]
    private static class RetireReward
    {
        private static IEnumerable<MethodBase> TargetMethods()
        {
            yield return AccessTools.Method(typeof(Reward), "Des");
            yield return AccessTools.Method(typeof(Reward), "OnDestroy");
        }

        private static void Prefix(Reward __instance)
        {
            if (rewards.Remove(__instance)) rewardEnabled(__instance) = false;
        }
    }

    private static void OfferPickups()
    {
        // Reserve before sending hits from this step. The same ordered stream
        // carries either the receipt or P2's death, so a late offer cannot
        // consume an item that the previous life never received.
        foreach (var collider in overlaps)
        {
            if (!collider || !collider.isActiveAndEnabled || !rewardColliders.TryGetValue(collider, out var reward) ||
                !reward || !rewards.TryGetValue(reward, out int id) || !reward.isActiveAndEnabled ||
                reward.Lifetime < 0 || !rewardEnabled(reward)) continue;
            var grant = new HeroPeerAction {
                Kind = HeroCombatSyncKind.PeerPickup, Epoch = epoch, LifeSeq = lifeSeq,
                EffectId = lastPickup + 1, RewardId = id
            };
            if (!Send(NetworkSession.Instance!, grant)) return;
            lastPickup = grant.EffectId;
            pendingPickups.Add(lastPickup, reward);
            rewardEnabled(reward) = false;
        }
    }

    private static void ConfirmPickup(in HeroPeerAction receipt)
    {
        if (!pendingPickups.TryGetValue(receipt.EffectId, out var reward)) return;
        if (reward && rewards.TryGetValue(reward, out int id))
        {
            if (receipt.RewardId != id) return;
            rewards.Remove(reward);
            DesReward(reward, Array.Empty<object>());
        }
        pendingPickups.Remove(receipt.EffectId);
    }

    internal static void ReturnUnclaimedPickups()
    {
        foreach (var reward in pendingPickups.Values)
            if (reward && rewards.ContainsKey(reward) && reward.Lifetime >= 0) rewardEnabled(reward) = true;
        pendingPickups.Clear();
    }

    private static void ApplyPickup(CoopActor actor, in HeroPeerAction grant)
    {
        if (grant.EffectId <= lastPickup) return;
        lastPickup = grant.EffectId;
        if (actor.Dead || !actor.Player) return;
        var tool = EquipmentVisuals.Prefab(SupplyTool).GetComponent<RewardTool>();
        if (!tool.RewardCfgIds.Contains(grant.RewardId)) return;
        var row = BaseSingleTon<ConfigManager>.Instance.cfgReward[grant.RewardId];
        using (actor.Enter())
        {
            // Never execute a script received over the wire.
            ToolFun.ExecuteEvents(row.effect);
            Send(NetworkSession.Instance!, grant);
            var reward = EquipmentVisuals.Prefab(row.prefab).GetComponent<Reward>();
            ToolFun.ShowEffect(reward.创主角身上的特效, Player.Heart.position);
            AudioMgr.PlaySound(reward.EatClip);
        }
    }

    private static void ClearSupplies()
    {
        // Drops survive a player's revival, but never a retry or a new scene.
        foreach (var root in supplies)
        {
            if (!root) continue;
            root.SetActive(false);
            Object.Destroy(root);
        }
        supplies.Clear();
        rewards.Clear();
        rewardColliders.Clear();
        pendingPickups.Clear();
        supplyToolPrefab = null;
    }
}
