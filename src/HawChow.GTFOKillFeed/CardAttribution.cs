using System;
using System.Collections.Generic;
using System.Reflection;
using Gear;
using HarmonyLib;
using Player;
using UnityEngine;

namespace HawChow.GTFOKillFeed;

// Only the synchronous call that produced damage can supply a firing or deployment context.
internal static class CardAttribution
{
    internal readonly struct Context
    {
        internal readonly GearOrigin Origin;
        internal readonly PlayerAgent Player;
        internal readonly ItemEquippable Item;
        internal readonly uint Category;
        internal readonly string Name;
        internal readonly uint Checksum;
        internal Context(GearOrigin origin, PlayerAgent player, ItemEquippable item, uint category, string name = null, uint checksum = 0u)
        { Origin = origin; Player = player; Item = item; Category = category; Name = name; Checksum = checksum; }
    }
    [ThreadStatic] internal static Context Active;
    internal static void Reset() => Active = default;

    private static GearCredit Credit(GearOrigin origin, ItemEquippable item, string deployedModel = null, uint fallbackChecksum = 0u)
    {
        string name = Name(item, deployedModel);
        uint checksum = fallbackChecksum != 0u ? fallbackChecksum : GearIconApi.Checksum(item);
        string path = GearIconApi.Path(checksum);
        if (GearIconPolicy.ShouldRequestGeneration(checksum, path)) GearIconApi.RequestIcon(item);
        return new GearCredit(origin, name, checksum, path);
    }

    private static uint Category(ItemEquippable item) => item?.GearCategoryData?.persistentID ?? 0;
    private static string Name(ItemEquippable item, string deployedModel = null)
    {
        if (item == null) return null;
        string archetype = null, label = null, model = deployedModel;
        try { archetype = item.ArchetypeName; } catch { }
        try { label = item.PublicName; } catch { }
        if (string.IsNullOrWhiteSpace(model)) try { model = item.GearIDRange?.PublicGearName; } catch { }
        return GearNameText.DisplayName(archetype, label, model);
    }
    private static GearOrigin Slot(InventorySlot slot) => slot switch
    {
        InventorySlot.GearStandard => GearOrigin.Primary,
        InventorySlot.GearSpecial => GearOrigin.Special,
        InventorySlot.GearMelee => GearOrigin.Melee,
        InventorySlot.GearClass => GearOrigin.Tool,
        _ => GearOrigin.Unknown
    };
    private static readonly InventorySlot[] Slots = { InventorySlot.GearStandard, InventorySlot.GearSpecial, InventorySlot.GearMelee, InventorySlot.GearClass };

    internal static void Gun(BulletWeapon weapon)
    {
        Active = default;
        if (!Plugin.MasterEnabled) { Active = default; return; }
        try
        {
            if (weapon?.Owner?.Owner?.IsLocal != true) return;
            var slot = Slot(weapon.ItemDataBlock.inventorySlot);
            if (slot == GearOrigin.Primary || slot == GearOrigin.Special)
                Active = new Context(slot, weapon.Owner, weapon, Category(weapon), null, GearIconApi.Checksum(weapon));
        }
        catch { }
    }
    internal static void Turret(SentryGunInstance_Firing_Bullets gun, bool damaging)
    {
        Active = default;
        try
        {
            var core = gun?.m_core;
            bool ownerLocal = core?.Owner?.Owner?.IsLocal == true;
            if (!GearIconPolicy.SentryObserve(Plugin.MasterEnabled, ownerLocal)) return;
            GearIDRange range = core.GearIDRange;
            uint checksum = GearIconApi.Checksum(range);
            if (!HostToolGear.SentryKnown(checksum))
            {
                string path = GearIconApi.Path(checksum);
                GearIconApi.RequestIcon(range, checksum, path);
                HostToolGear.ObserveSentry(new GearCredit(GearOrigin.Sentry, range?.PublicGearName, checksum, path));
            }
            if (!GearIconPolicy.SentryActivate(Plugin.MasterEnabled, ownerLocal, damaging)) return;
            Active = new Context(GearOrigin.Sentry, core.Owner, null, 0, range?.PublicGearName, checksum);
        }
        catch { }
    }
    internal static void Mine(MineDeployerInstance_Detonate_Explosive mine)
    {
        Active = default;
        if (!Plugin.MasterEnabled) { Active = default; return; }
        try
        {
            var core = mine?.m_core;
            if (core?.Owner?.Owner?.IsLocal != true) return;
            var item = mine.GetComponent<MineDeployerInstance>();
            GearCredit credit = Credit(GearOrigin.Mine, item);
            HostToolGear.ObserveMine(core.GearCategoryId, credit);
            Active = new Context(GearOrigin.Mine, core.Owner, item, core.GearCategoryId, null, credit.GearChecksum);
        }
        catch { }
    }

    // F9 preview cards are samples, not kills: give each sample the gear identity of the local player's
    // equipped slot through the same checksum -> path -> PostIconJobs pipeline as a lethal credit. When
    // no equipped gear can be read the sample keeps its label and the fixed placeholder slot.
    internal static GearCredit Preview(GearOrigin origin, string fallbackName)
    {
        try
        {
            InventorySlot slot = origin == GearOrigin.Special ? InventorySlot.GearSpecial : InventorySlot.GearStandard;
            PlayerBackpack backpack = PlayerBackpackManager.LocalBackpack;
            if (backpack != null && backpack.TryGetBackpackItem(slot, out BackpackItem bp))
            {
                ItemEquippable item = bp?.Instance?.TryCast<ItemEquippable>();
                if (item != null) return Credit(origin, item);
                GearIDRange range = bp?.GearIDRange;
                if (range != null)
                {
                    uint checksum = GearIconApi.Checksum(range);
                    string path = GearIconApi.Path(checksum);
                    if (GearIconPolicy.ShouldRequestGeneration(checksum, path)) GearIconApi.RequestIcon(range);
                    return new GearCredit(origin, fallbackName, checksum, path);
                }
            }
        }
        catch { }
        return new GearCredit(origin, fallbackName);
    }

    // 1.2.56: a host-authoritative local melee kill lost its weapon identity on the wire. Read only
    // this player's own GearMelee slot/checksum (never the held weapon) and keep a Melee label without
    // inventing a name/icon when the slot cannot be read.
    internal static GearCredit Melee(ulong killerLookup)
    {
        if (!Plugin.MasterEnabled || killerLookup == 0UL) return default;
        try
        {
            var player = PlayerManager.GetLocalPlayerAgent()?.Owner;
            if (player == null || player.Lookup != killerLookup) return default;
            if (!PlayerBackpackManager.TryGetItem(player, InventorySlot.GearMelee, out BackpackItem bp))
                return new GearCredit(GearOrigin.Melee);
            var item = bp?.Instance?.TryCast<ItemEquippable>();
            GearIDRange range = bp?.GearIDRange;
            uint itemChecksum = GearIconApi.Checksum(item);
            uint checksum = HostKillMeleeSource.PreferChecksum(itemChecksum, GearIconApi.Checksum(range));
            if (checksum != 0u)
            {
                if (itemChecksum != 0u && item != null) return Credit(GearOrigin.Melee, item);
                string name = Name(item);
                string path = GearIconApi.Path(checksum);
                if (GearIconPolicy.ShouldRequestGeneration(checksum, path))
                {
                    if (range != null) GearIconApi.RequestIcon(range);
                    else if (item != null) GearIconApi.RequestIcon(item);
                }
                return new GearCredit(GearOrigin.Melee, name, checksum, path);
            }
            return item != null ? Credit(GearOrigin.Melee, item) : new GearCredit(GearOrigin.Melee);
        }
        catch { return default; }
    }

    // Never fall back to the currently wielded gun on a delayed event. A category must match exactly one slot.
    internal static GearCredit Capture(DamageRoot root)
    {
        if (!root.LocalSource || root.PlayerLookup == 0) return default;
        var active = Active;
        var category = root.GearCategoryId;
        if (root.Origin == DamageOrigin.Fire) return new GearCredit(GearOrigin.Fire);
        if (root.Origin == DamageOrigin.Push) return new GearCredit(GearOrigin.Push);
        bool melee = root.Origin == DamageOrigin.Melee;
        try
        {
            var player = PlayerManager.GetLocalPlayerAgent()?.Owner;
            if (player == null || player.Lookup != root.PlayerLookup) return default;
            bool same = !melee && active.Player?.Owner?.Lookup == player.Lookup;
            if (same && (active.Origin == GearOrigin.Mine && root.Origin == DamageOrigin.Other
                || active.Origin == GearOrigin.Sentry && root.Origin == DamageOrigin.Bullet))
            {
                ItemEquippable attributed = active.Item;
                if (PlayerBackpackManager.TryGetItem(player, InventorySlot.GearClass, out BackpackItem tool))
                {
                    var item = tool?.Instance?.TryCast<ItemEquippable>();
                    bool sentry = active.Origin == GearOrigin.Sentry && item?.TryCast<SentryGunFirstPerson>() != null
                        && (category == 0 || Category(item) == category);
                    bool mine = active.Origin == GearOrigin.Mine && active.Category != 0 && Category(item) == active.Category
                        && item?.TryCast<MineDeployerFirstPerson>() != null;
                    if (sentry || mine) attributed = item;
                }
                return Credit(active.Origin, attributed, active.Name, active.Checksum);
            }
            if (same && root.Origin == DamageOrigin.Bullet && active.Item != null
                && (category == 0 || active.Category == 0 || category == active.Category))
                return Credit(active.Origin, active.Item);
            if (!melee && category == 0) return default;
            GearCredit match = default;
            foreach (InventorySlot slot in Slots)
            {
                if (melee && slot != InventorySlot.GearMelee) continue;
                if (root.Origin == DamageOrigin.Bullet && slot == InventorySlot.GearMelee) continue;
                if (!PlayerBackpackManager.TryGetItem(player, slot, out BackpackItem bp)) continue;
                var item = bp?.Instance?.TryCast<ItemEquippable>();
                if (item == null || (category != 0 && category != Category(item))) continue;
                if (match.Origin != GearOrigin.Unknown) return default;
                GearOrigin origin = Slot(slot);
                if (origin == GearOrigin.Tool)
                {
                    if (item.TryCast<SentryGunFirstPerson>() != null) origin = GearOrigin.Sentry;
                    else if (item.TryCast<MineDeployerFirstPerson>() != null) origin = GearOrigin.Mine;
                }
                match = Credit(origin, item);
            }
            if (match.Origin != GearOrigin.Unknown) return match;
        }
        catch { }
        return melee ? new GearCredit(GearOrigin.Melee) : default;
    }
}

[HarmonyPatch]
internal static class CardGunPatch
{
    private static IEnumerable<MethodBase> TargetMethods()
    {
        foreach (Type type in new[] { typeof(BulletWeapon), typeof(Shotgun), typeof(BulletWeaponSynced), typeof(ShotgunSynced) })
        {
            var method = AccessTools.DeclaredMethod(type, "Fire", new[] { typeof(bool) });
            if (method != null) yield return method;
        }
    }
    [HarmonyPrefix] private static void Prefix(BulletWeapon __instance, out CardAttribution.Context __state)
    { __state = CardAttribution.Active; CardAttribution.Gun(__instance); }
    [HarmonyFinalizer] private static Exception Finalizer(CardAttribution.Context __state, Exception __exception)
    { CardAttribution.Active = __state; return __exception; }
}

[HarmonyPatch(typeof(SentryGunInstance_Firing_Bullets), "FireBullet")]
internal static class CardSentryPatch
{
    [HarmonyPrefix] private static void Prefix(SentryGunInstance_Firing_Bullets __instance, bool doDamage, out CardAttribution.Context __state)
    { __state = CardAttribution.Active; CardAttribution.Turret(__instance, doDamage); }
    [HarmonyFinalizer] private static Exception Finalizer(CardAttribution.Context __state, Exception __exception)
    { CardAttribution.Active = __state; return __exception; }
}

// 1.2.63 review: verified second native sentry fire entry point. Its first argument is isMaster
// (not doDamage), so it only opens a damaging context on the host; owner-local identity is still
// observed on guests with isMaster=false.
[HarmonyPatch(typeof(SentryGunInstance_Firing_Bullets), "UpdateFireShotgunSemi")]
internal static class CardSentryShotgunPatch
{
    [HarmonyPrefix] private static void Prefix(SentryGunInstance_Firing_Bullets __instance, bool isMaster, out CardAttribution.Context __state)
    { __state = CardAttribution.Active; CardAttribution.Turret(__instance, isMaster); }
    [HarmonyFinalizer] private static Exception Finalizer(CardAttribution.Context __state, Exception __exception)
    { CardAttribution.Active = __state; return __exception; }
}

[HarmonyPatch(typeof(MineDeployerInstance_Detonate_Explosive), "DoExplode")]
internal static class CardMinePatch
{
    [HarmonyPrefix] private static void Prefix(MineDeployerInstance_Detonate_Explosive __instance, out CardAttribution.Context __state)
    { __state = CardAttribution.Active; CardAttribution.Mine(__instance); }
    [HarmonyFinalizer] private static Exception Finalizer(CardAttribution.Context __state, Exception __exception)
    { CardAttribution.Active = __state; return __exception; }
}

[HarmonyPatch(typeof(Dam_EnemyDamageBase), "ReceiveExplosionDamage")]
internal static class CardMineDamagePatch
{
    [HarmonyPrefix] private static void Prefix(Dam_EnemyDamageBase __instance, pExplosionDamageData data, out DamageScope __state)
        => __state = KillTracker.Guard(() => KillTracker.BeginMine(__instance, data));
    [HarmonyFinalizer] private static Exception Finalizer(Dam_EnemyDamageBase __instance, DamageScope __state, Exception __exception, bool __runOriginal)
        => __state == null ? __exception : KillTracker.End(__runOriginal ? __instance : null, __state, __exception);
}
