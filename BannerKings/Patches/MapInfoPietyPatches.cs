using BannerKings.Managers.Institutions.Religions;
using BannerKings.Settings;
using BannerKings.UI;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.ViewModelCollection;
using TaleWorlds.CampaignSystem.ViewModelCollection.Map.MapBar;

namespace BannerKings.Patches
{
    // Surfaces piety in the campaign HUD's right-side info bar by adding a
    // MapInfoItemVM("piety", ...) to MapInfoVM.PrimaryInfoItems. Replaces
    // the older MapBarMixin / MapBarExtension scheme — that pair tried to
    // bind extra DataSourceProperty fields on MapInfoVM and inject XML
    // alongside the existing TopInfoBar/BottomInfoBar ListPanels, but
    // 1.3.x's right panel is a templated data-bound list and additions
    // belong in the data source (PrimaryInfoItems), not as XML siblings.
    //
    // Note: vanilla MapInfoVM.RefreshValues() does NOT clear PrimaryInfoItems
    // (it only refreshes existing items in place). Always reuse or deduplicate
    // the existing "piety" item instead of unconditionally allocating and
    // appending a new MapInfoItemVM on every RefreshValues call.
    internal static class MapInfoPietyPatches
    {
        private const string PietyVisualId = "piety";
        private static MapInfoItemVM _pietyItem;

        private static bool IsReligionActive()
        {
            return BannerKingsSettings.Instance?.EnableReligion == true
                && BannerKingsConfig.Instance?.ReligionsManager != null
                && Hero.MainHero != null;
        }

        private static void RemoveAllPietyItems(MapInfoVM instance)
        {
            var items = instance?.PrimaryInfoItems;
            if (items == null) return;

            for (int i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                if (item != null && (item == _pietyItem || item.VisualId == PietyVisualId))
                {
                    items.RemoveAt(i);
                }
            }
        }

        private static MapInfoItemVM EnsureSinglePietyItem(MapInfoVM instance)
        {
            var items = instance?.PrimaryInfoItems;
            if (items == null) return null;

            MapInfoItemVM kept = null;
            for (int i = items.Count - 1; i >= 0; i--)
            {
                var item = items[i];
                if (item != null && (item == _pietyItem || item.VisualId == PietyVisualId))
                {
                    if (kept == null)
                    {
                        kept = item;
                    }
                    else
                    {
                        items.RemoveAt(i);
                    }
                }
            }

            if (kept == null)
            {
                kept = new MapInfoItemVM(PietyVisualId, () =>
                {
                    var manager = BannerKingsConfig.Instance?.ReligionsManager;
                    var hero = Hero.MainHero;
                    var rel = (manager != null && hero != null) ? manager.GetHeroReligion(hero) : null;
                    int current = (rel != null && manager != null && hero != null)
                        ? (int)manager.GetPiety(rel, hero)
                        : 0;
                    return UIHelper.GetPietyTooltip(rel, hero, current);
                });
                items.Add(kept);
            }

            _pietyItem = kept;
            return kept;
        }

        private static void UpdatePietyItemValues(MapInfoItemVM item, Religion religion, bool updateForced)
        {
            int piety = (int)BannerKingsConfig.Instance.ReligionsManager.GetPiety(religion, Hero.MainHero);
            if (item.IntValue != piety || updateForced)
            {
                item.IntValue = piety;
                item.Value = CampaignUIHelper.GetAbbreviatedValueTextFromValue(piety);
            }
            item.HasWarning = piety < 0;
        }

        [HarmonyPatch(typeof(MapInfoVM), nameof(MapInfoVM.RefreshValues))]
        public static class RefreshValuesPatch
        {
            public static void Postfix(MapInfoVM __instance)
            {
                if (__instance?.PrimaryInfoItems == null) return;

                if (!IsReligionActive())
                {
                    RemoveAllPietyItems(__instance);
                    _pietyItem = null;
                    return;
                }

                var religion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(Hero.MainHero);
                if (religion == null)
                {
                    RemoveAllPietyItems(__instance);
                    _pietyItem = null;
                    return;
                }

                var item = EnsureSinglePietyItem(__instance);
                if (item != null)
                {
                    UpdatePietyItemValues(item, religion, true);
                }
            }
        }

        [HarmonyPatch(typeof(MapInfoVM), "UpdatePlayerInfo")]
        public static class UpdatePlayerInfoPatch
        {
            public static void Postfix(MapInfoVM __instance, bool updateForced)
            {
                if (__instance?.PrimaryInfoItems == null) return;

                if (!IsReligionActive())
                {
                    if (_pietyItem != null)
                    {
                        RemoveAllPietyItems(__instance);
                        _pietyItem = null;
                    }
                    return;
                }

                var religion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(Hero.MainHero);
                if (religion == null)
                {
                    if (_pietyItem != null)
                    {
                        RemoveAllPietyItems(__instance);
                        _pietyItem = null;
                    }
                    return;
                }

                var item = (_pietyItem != null && __instance.PrimaryInfoItems.Contains(_pietyItem))
                    ? _pietyItem
                    : EnsureSinglePietyItem(__instance);
                if (item != null)
                {
                    UpdatePietyItemValues(item, religion, updateForced);
                }
            }
        }
    }
}
