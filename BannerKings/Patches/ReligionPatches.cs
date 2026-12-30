using BannerKings.Settings;
using HarmonyLib;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.CampaignBehaviors;

namespace BannerKings.Patches
{
    internal class ReligionPatches
    {
        // Only suppress vanilla preacher intro lines when the BK religion system
        // is enabled AND the conversation hero is a BK-registered clergyman.
        // Previously all four postfixes did `__result = !bannerKings`, which
        // forcibly flipped vanilla's `false` to `true` for every non-BK preacher
        // (and whenever EnableReligion was off) without vanilla ever calling
        // SetPreacherTextVariables() — producing the broken empty-variable line
        // "I am . I am a humble follower of the fellowship known as the , ...".
        private static void SuppressVanillaPreacherIntroIfBK(ref bool __result)
        {
            if (BannerKingsSettings.Instance?.EnableReligion != true)
            {
                return;
            }

            var manager = BannerKingsConfig.Instance.ReligionsManager;
            var hero = Hero.OneToOneConversationHero;
            if (manager == null || hero == null || !hero.IsPreacher)
            {
                return;
            }

            if (manager.TryEnsureClergyman(hero))
            {
                __result = false;
            }
        }

        [HarmonyPatch(typeof(LordConversationsCampaignBehavior), "conversation_puritan_preacher_introduction_on_condition")]
        internal class PuritanPreacherPatch
        {
            private static void Postfix(ref bool __result) => SuppressVanillaPreacherIntroIfBK(ref __result);
        }

        [HarmonyPatch(typeof(LordConversationsCampaignBehavior), "conversation_minor_faction_preacher_introduction_on_condition")]
        internal class MinorFactionPreacherPatch
        {
            private static void Postfix(ref bool __result) => SuppressVanillaPreacherIntroIfBK(ref __result);
        }

        [HarmonyPatch(typeof(LordConversationsCampaignBehavior), "conversation_mystic_preacher_introduction_on_condition")]
        internal class MysticPreacherPatch
        {
            private static void Postfix(ref bool __result) => SuppressVanillaPreacherIntroIfBK(ref __result);
        }

        [HarmonyPatch(typeof(LordConversationsCampaignBehavior), "conversation_messianic_preacher_introduction_on_condition")]
        internal class MessianicPatch
        {
            private static void Postfix(ref bool __result) => SuppressVanillaPreacherIntroIfBK(ref __result);
        }
    }
}
