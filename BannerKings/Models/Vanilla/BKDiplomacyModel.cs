using Helpers;
using BannerKings.Behaviours.Diplomacy;
using BannerKings.Behaviours.Diplomacy.Wars;
using BannerKings.Extensions;
using BannerKings.Managers.Institutions.Religions;
using BannerKings.Managers.Institutions.Religions.Faiths;
using BannerKings.Managers.Titles.Governments;
using BannerKings.Managers.Titles;
using BannerKings.Utils.Models;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.Election;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using System;
using TaleWorlds.Core;
using BannerKings.Behaviours.Mercenary;
using BannerKings.Models.Vanilla.Abstract;
using BannerKings.CampaignContent.Traits;
using BannerKings.Managers.Skills;
using BannerKings.Settings;

namespace BannerKings.Models.Vanilla
{
    public class BKDiplomacyModel : DiplomacyModel
    {
        public override int MaxNeutralRelationLimit => BannerKingsSettings.Instance.FriendlyThreshold;
        public override int MinNeutralRelationLimit => BannerKingsSettings.Instance.HostileThreshold;

        // ── Kingdom-screen freeze fix ───────────────────────────────────────
        // GetScoreOfDeclaringWar is the diplomacy-screen chokepoint:
        // KingdomDiplomacyVM.RefreshDiplomacyList funnels truce / alliance /
        // pact-cost queries plus GetScoreOfDeclaringPeace through it for every
        // kingdom pair, and each call runs O(fiefs²) MapDistanceModel
        // pathfinding inside GetBorder. The plain numeric score is
        // deterministic for a campaign-day, so memoise it keyed by the faction
        // triple + casus belli and flush the table on day rollover. The
        // explanations path (live tooltips, warReason breakdown) bypasses this.
        // Touched from both the UI thread and the campaign AI thread, so every
        // access is serialised under _warScoreCacheLock; the heavy computation
        // runs outside the lock.
        private static readonly object _warScoreCacheLock = new object();
        private static readonly Dictionary<ValueTuple<IFaction, IFaction, IFaction, CasusBelli>, float> _warScoreCache
            = new Dictionary<ValueTuple<IFaction, IFaction, IFaction, CasusBelli>, float>();
        private static int _warScoreCacheDay = -1;

        // v1.9.11.5 — per-day memo for the clan-INDEPENDENT heavy terms of the war
        // score. The score cache above keys on evaluatingClan (to capture the cheap
        // relations / personality / trait-gold deltas), which dragged these
        // expensive, clan-independent computations into a per-voting-clan recompute:
        // GetBorder is O(fiefs1 x fiefs2) navmesh pathfinds, CalculateWarStats is
        // O(fiefs) called once per other enemy, CalculateThreatFactor is O(kingdoms).
        // CalculateSupport / KingdomElection evaluate the score for every clan in the
        // realm, so without this the border pathfind ran N times per pair per day.
        // Keyed on the faction pair, cleared per day. ConcurrentDictionary because
        // both the campaign-AI and UI threads reach this.
        private static int _pairCacheDay = -1;
        private static readonly ConcurrentDictionary<(IFaction, IFaction), float> _threatFactorCache = new();
        private static readonly ConcurrentDictionary<(IFaction, IFaction), WarStats> _warStatsCache = new();
        private static readonly ConcurrentDictionary<(IFaction, IFaction), ValueTuple<Settlement, Settlement>> _borderCache = new();

        private static void EnsurePairCacheDay()
        {
            int day = (int)CampaignTime.Now.ToDays;
            if (_pairCacheDay != day)
            {
                _threatFactorCache.Clear();
                _warStatsCache.Clear();
                _borderCache.Clear();
                _pairCacheDay = day;
            }
        }

        public override int GetCharmExperienceFromRelationGain(Hero hero, float relationChange, ChangeRelationAction.ChangeRelationDetail detail)
        {
            int xp = base.GetCharmExperienceFromRelationGain(hero, relationChange, detail);
            if (xp < BannerKingsSettings.Instance.CharmXpThreshold) 
                return 0;

            if (xp > 0)
                xp = (int)MathF.Max(1f, xp * BannerKingsSettings.Instance.CharmXpMultiplier);

            return xp;
        }

        public override ExplainedNumber WillMercenaryDeclareWar(Kingdom kingdom, Clan firedMercenary, bool explanations = false)
        {
            ExplainedNumber cost = new ExplainedNumber(firedMercenary.Leader.GetTraitLevel(DefaultTraits.Honor) * -50f,
                explanations,
                new TextObject("{=vrm5pNf3}Honor of {HERO}")
                .SetTextVariable("HERO", firedMercenary.Leader.Name));

            float strength = firedMercenary.CurrentTotalStrength;
            if (strength < (kingdom.CurrentTotalStrength - strength) * 0.1f)
                cost.Add(-1000f, new TextObject("{=!}{CLAN} is too weak in relation to {KINGDOM}")
                    .SetTextVariable("CLAN", firedMercenary.Name)
                    .SetTextVariable("KINGDOM", kingdom.Name));

            if (firedMercenary.IsOutlaw)
                cost.Add(100f, new TextObject("{=!}{CLAN} are outlaws")
                        .SetTextVariable("CLAN", firedMercenary.Name)
                        .SetTextVariable("KINGDOM", kingdom.Name));

            if (firedMercenary.IsMafia)
                cost.Add(50f, new TextObject("{=!}{CLAN} are outlaws")
                        .SetTextVariable("CLAN", firedMercenary.Name)
                        .SetTextVariable("KINGDOM", kingdom.Name));

            float desire = GetScoreOfMercenaryToJoinKingdom(firedMercenary, kingdom) -
                GetScoreOfMercenaryToLeaveKingdom(firedMercenary, kingdom);
            cost.Add(desire, new TextObject("{=!}Desire to leave {KINGDOM}")
                        .SetTextVariable("KINGDOM", kingdom.Name));

            return cost;
        }

        public override ExplainedNumber GetRightInnfluenceCost(ContractRight right, Hero suzerain, Hero vassal)
        {
            ExplainedNumber cost = new ExplainedNumber(right.Influence);

            return cost;
        }

        public override ExplainedNumber WillSuzerainAcceptRight(ContractRight right, Hero suzerain, Hero vassal)
        {
            ExplainedNumber cost = new ExplainedNumber(-10f);
            cost.Add(suzerain.GetRelation(vassal), new TextObject("{=aPEQXOTV}Relationship with {HERO}")
                .SetTextVariable("HERO", vassal.Name));

            return cost;
        }

        public override void AddProposeDiplomacyCostEffects(Hero proposer, ref ExplainedNumber result)
        {
            Utils.Helpers.ApplyTraitEffect(proposer, DefaultTraitEffects.Instance.CalculatingProposals, ref result);
            Utils.Helpers.ApplyPerk(BKPerks.Instance.LordshipSenateOrator, proposer, ref result, false);
        }

        public override int GetInfluenceCostOfAnnexation(Clan proposingClan) =>
            MathF.Round(GetAnnexationCostExplained(proposingClan).ResultNumber);

        public override ExplainedNumber GetAnnexationCostExplained(Clan proposingClan, Town town = null)
        {
            ExplainedNumber cost = new ExplainedNumber(200f);
            cost.Add(BannerKingsConfig.Instance.InfluenceModel.CalculateInfluenceCap(proposingClan).ResultNumber * 0.2f,
                new TextObject("{=wwYABLRd}Clan Influence Limit"));

            if (proposingClan.Kingdom != null)
            {
                if (proposingClan.Kingdom.ActivePolicies.Contains(DefaultPolicies.FeudalInheritance))
                {
                    cost.AddFactor(1f);
                }

                if (proposingClan.Kingdom.ActivePolicies.Contains(DefaultPolicies.PrecarialLandTenure) && proposingClan == proposingClan.Kingdom.RulingClan)
                {
                    cost.AddFactor(-0.5f);
                }
            }

            if (town != null) 
            {
                if (town.IsOwnerUnassigned) cost.AddFactor(-0.5f, new TextObject("{=!}Contested fief"));
            }

            GetPerkEffectsOnKingdomDecisionInfluenceCost(proposingClan, ref cost);
            AddProposeDiplomacyCostEffects(proposingClan.Leader, ref cost);
            // A diplomatic fee is never negative — perk/policy reductions or a
            // negative influence cap must not turn a cost into a payout.
            cost.LimitMin(0f);
            return cost;
        }

        public override int GetInfluenceCostOfExpellingClan(Clan proposingClan) =>
            MathF.Round(GetInfluenceCostOfExpellingClanExplained(proposingClan).ResultNumber);

        public ExplainedNumber GetInfluenceCostOfExpellingClanExplained(Clan proposingClan)
        {
            ExplainedNumber cost = new ExplainedNumber(200f);
            cost.Add(BannerKingsConfig.Instance.InfluenceModel.CalculateInfluenceCap(proposingClan).ResultNumber * 0.2f,
                new TextObject("{=wwYABLRd}Clan Influence Limit"));

            GetPerkEffectsOnKingdomDecisionInfluenceCost(proposingClan, ref cost);
            AddProposeDiplomacyCostEffects(proposingClan.Leader, ref cost);
            // A diplomatic fee is never negative — perk/policy reductions or a
            // negative influence cap must not turn a cost into a payout.
            cost.LimitMin(0f);
            return cost;
        }

        public override int GetInfluenceCostOfProposingWar(Clan proposingClan) =>
            MathF.Round(GetInfluenceCostOfProposingWarExplained(proposingClan).ResultNumber);

        public ExplainedNumber GetInfluenceCostOfProposingWarExplained(Clan proposingClan)
        {
            ExplainedNumber cost = new ExplainedNumber(200f);
            if (proposingClan.Kingdom.ActivePolicies.Contains(DefaultPolicies.WarTax) && proposingClan == proposingClan.Kingdom.RulingClan)
            {
                cost.AddFactor(1f);
            }

            cost.Add(BannerKingsConfig.Instance.InfluenceModel.CalculateInfluenceCap(proposingClan).ResultNumber * 0.2f,
                new TextObject("{=wwYABLRd}Clan Influence Limit"));

            GetPerkEffectsOnKingdomDecisionInfluenceCost(proposingClan, ref cost);
            AddProposeDiplomacyCostEffects(proposingClan.Leader, ref cost);
            // A diplomatic fee is never negative — perk/policy reductions or a
            // negative influence cap must not turn a cost into a payout.
            cost.LimitMin(0f);
            return cost;
        }

        protected void GetPerkEffectsOnKingdomDecisionInfluenceCost(Clan proposingClan, ref ExplainedNumber cost)
        {
            if (proposingClan.Leader.GetPerkValue(DefaultPerks.Charm.Firebrand))
            {
                cost.AddFactor(DefaultPerks.Charm.Firebrand.PrimaryBonus, DefaultPerks.Charm.Firebrand.Name);
            }
        }

        public override int GetInfluenceCostOfProposingPeace(Clan proposingClan) =>
            MathF.Round(GetInfluenceCostOfProposingPeaceExplained(proposingClan).ResultNumber);

        public ExplainedNumber GetInfluenceCostOfProposingPeaceExplained(Clan proposingClan)
        {
            ExplainedNumber cost = new ExplainedNumber(100f);
            cost.Add(BannerKingsConfig.Instance.InfluenceModel.CalculateInfluenceCap(proposingClan).ResultNumber * 0.2f,
                new TextObject("{=wwYABLRd}Clan Influence Limit"));

            GetPerkEffectsOnKingdomDecisionInfluenceCost(proposingClan, ref cost);
            AddProposeDiplomacyCostEffects(proposingClan.Leader, ref cost);
            // A diplomatic fee is never negative — perk/policy reductions or a
            // negative influence cap must not turn a cost into a payout.
            cost.LimitMin(0f);
            return cost;
        }

        // Mercenary Contracts MCM toggle off → vanilla scoring for hire / sack /
        // join / leave, so other mercenary mods see unmodified behaviour.
        public override float GetScoreOfKingdomToHireMercenary(Kingdom kingdom, Clan mercenaryClan) =>
            Settings.BannerKingsSettings.MercenaryContractsEnabled
                ? KingdomRecruitMercenary(kingdom, mercenaryClan).ResultNumber
                : base.GetScoreOfKingdomToHireMercenary(kingdom, mercenaryClan);

        public ExplainedNumber KingdomRecruitMercenary(Kingdom kingdom, Clan mercenaryClan, bool explanations = false)
        {
            int commanders = 0;
            foreach (Clan clan in kingdom.Clans)
                commanders += clan.WarPartyLimit;

            float baseResult = (kingdom.Fiefs.Count * 4f) - (kingdom.Fiefs.Count * commanders) * 12f;
            ExplainedNumber result = new ExplainedNumber(MathF.Max(baseResult, 0f), 
                explanations,
                new TextObject("{=!}{KINGDOM} needs more fighting forces").SetTextVariable("KINGDOM", kingdom.Name));
            float strength = kingdom.CurrentTotalStrength;
            if (mercenaryClan.Kingdom == kingdom)
                strength -= mercenaryClan.CurrentTotalStrength;

            var enemies = FactionHelper.GetEnemyKingdoms(kingdom);
            foreach (Kingdom enemy in enemies)
                result.Add(((enemy.CurrentTotalStrength * 1.1f) - strength) * 0.1f, new TextObject("{=!}War against {KINGDOM}")
                    .SetTextVariable("KINGDOM", enemy.Name));

            if (enemies.IsEmpty()) result.Add(-20f, new TextObject("{=!}No wars being fought"));
            float baseNumber = MathF.Abs(result.BaseNumber);

            if (kingdom.KingdomBudgetWallet > 100000) result.Add(baseNumber * 0.1f, new TextObject("{=!}{KINGDOM} has significant budget for sellswords")
                    .SetTextVariable("KINGDOM", kingdom.Name));
            else if (kingdom.KingdomBudgetWallet > 50000) result.Add(baseNumber * 0.05f, new TextObject("{=!}{KINGDOM} has extra budget for sellswords")
                    .SetTextVariable("KINGDOM", kingdom.Name));

            // Vanilla can call into this immediately after a hero death,
            // when RulingClan reassignment hasn't happened yet (or the
            // kingdom's RulingClan has no Leader because succession is
            // pending). Without these guards, the daily mercenary-recruit
            // model NREs the entire diplomacy tick.
            Hero ruler = kingdom.RulingClan?.Leader;
            if (ruler == null) return result;
            if (mercenaryClan.IsOutlaw)
            {
                result.Add(baseNumber * (ruler.GetTraitLevel(DefaultTraits.Honor) * -0.2f), 
                    new TextObject("{=!}{HERO}'s opinion of outlaws")
                    .SetTextVariable("HERO", ruler.Name));
            }

            float zealotry = 1f;
            if (mercenaryClan.IsSect)
            {
                zealotry += ruler.GetTraitLevel(BKTraits.Instance.Zealous) * 0.2f;
            }

            if (mercenaryClan.IsMafia)
            {
                result.Add(baseNumber * (ruler.GetTraitLevel(DefaultTraits.Generosity) * 0.2f),
                    new TextObject("{=!}{HERO}'s opinion of mafias")
                    .SetTextVariable("HERO", ruler.Name));
            }

            result.Add(baseNumber * (ruler.GetTraitLevel(BKTraits.Instance.Humble) * 0.1f),
                    new TextObject("{=!}Personality trait ({TRAIT})")
                    .SetTextVariable("TRAIT", BKTraits.Instance.Humble.Name));

            Religion rulerReligion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(ruler);
            Religion mercenaryReligion = mercenaryClan.Leader != null
                ? BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(mercenaryClan.Leader)
                : null;

            if (rulerReligion != null)
            {
                if (mercenaryReligion != null)
                {
                    FaithStance stance = rulerReligion.GetStance(mercenaryReligion.Faith);
                    if (stance == FaithStance.Tolerated)
                    {
                        if (mercenaryClan.IsSect && rulerReligion.Faith.Equals(mercenaryReligion.Faith))
                            result.Add(baseNumber * (1f * zealotry) + 15f, new TextObject("{=!}Shared faith (Sect)"));
                        else result.Add(baseNumber * (0.25f * zealotry) + 15f, new TextObject("{=Pcy4iFnT}Shared faith"));
                    }
                    else if (stance == FaithStance.Untolerated) result.Add(baseNumber * (-0.3f * zealotry) - 25f, new TextObject("{=!}Faith differences"));
                    else result.Add(baseNumber * (-0.5f * zealotry) - 60f, new TextObject("{=!}Faith differences"));
                }
                else result.Add(baseNumber * (-0.3f * zealotry) - 25f, new TextObject("{=!}Faith differences"));
            }

            if (mercenaryClan.Culture == kingdom.Culture) result.Add(baseNumber * 0.2f, GameTexts.FindText("str_culture"));

            if (mercenaryClan.Leader != null)
            {
                result.Add(baseNumber * (mercenaryClan.Leader.GetRelation(ruler) * 0.01f),
                    new TextObject("{=nnYfQnWv}{HERO1}`s opinion of {HERO2}")
                    .SetTextVariable("HERO1", ruler.Name)
                    .SetTextVariable("HERO2", mercenaryClan.Leader.Name));
            }

            MercenaryCareer career = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKMercenaryCareerBehavior>()
                .GetCareer(mercenaryClan);

            if (career != null)
            {
                float factor = mercenaryClan.Tier switch
                {
                    < 2 => 0.0f,
                    < 3 => 0.15f,
                    < 4 => 0.3f,
                    _ => 0.5f
                };

                result.Add(baseNumber * (career.Reputation - factor), new TextObject("{=!}Reputation"));

                if (career.Kingdom == kingdom && career.HasActiveContractTerm)
                    result.Add(baseNumber * (career.ContractDueDate.RemainingDaysFromNow / CampaignTime.DaysInYear), 
                        new TextObject("{=!}Contract due date"));

                foreach (Town town in kingdom.Fiefs)
                    if (town.LastCapturedBy == mercenaryClan)
                        result.Add(baseNumber  * 0.15f, town.Name);
            }

            return result;
        }

        public override float GetScoreOfKingdomToSackMercenary(Kingdom kingdom, Clan mercenaryClan) =>
            Settings.BannerKingsSettings.MercenaryContractsEnabled
                ? KingdomSackMercenary(kingdom, mercenaryClan).ResultNumber
                : base.GetScoreOfKingdomToSackMercenary(kingdom, mercenaryClan);

        public ExplainedNumber KingdomSackMercenary(Kingdom kingdom, Clan mercenaryClan, bool explanations = false)
        {
            if (FactionHelper.GetEnemyKingdoms(kingdom).Any() && kingdom.MercenaryWallet > 0)
                return new ExplainedNumber(0f);

            ExplainedNumber result = new ExplainedNumber(base.GetScoreOfKingdomToSackMercenary(kingdom, mercenaryClan), explanations);

            if (result.ResultNumber > 0)
            {
                MercenaryCareer career = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKMercenaryCareerBehavior>()
                    .GetCareer(mercenaryClan);

                if (career != null)
                {
                    if (career.Kingdom == kingdom && career.HasActiveContractTerm)
                        result.AddFactor(-0.8f, new TextObject("{=!}Contract due date"));
                }

                foreach (Town town in kingdom.Fiefs)
                    if (town.LastCapturedBy == mercenaryClan)
                        result.Add(-0.15f, town.Name);
            }

            return result;
        }

        public override ExplainedNumber GetMercenaryDownPayment(Clan mercenaryClan, Kingdom kingdom, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(kingdom.RulingClan.Gold * 0.05f, 
                explanations, 
                new TextObject("{=!}Ruler's wealth"));
            result.LimitMin(0f);

            result.Add(mercenaryClan.CurrentTotalStrength * mercenaryClan.MercenaryAwardMultiplier / 2f, new TextObject("{=!}Military force of {CLAN}")
                .SetTextVariable("CLAN", mercenaryClan.Name));

            MercenaryCareer career = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKMercenaryCareerBehavior>().GetCareer(mercenaryClan);
            if (career != null)
            {
                result.AddFactor(career.Reputation - 1f, new TextObject("{=!}Mercenary reputation ({REPUTATION}%)")
                .SetTextVariable("REPUTATION", (career.Reputation * 100f).ToString())); 
            } 
            else result.AddFactor(-1f, new TextObject("{=!}Mercenary reputation ({REPUTATION}%)")
                .SetTextVariable("REPUTATION", 0f));

            if (mercenaryClan.IsSect) result.AddFactor(-0.8f, new TextObject("{=!}Sect"));
            Utils.Helpers.ApplyPerk(BKPerks.Instance.LordshipSellswordCareer, mercenaryClan.Leader, ref result);
            return result;
        }

        public ExplainedNumber GetMercenaryPietyCost(Clan mercenaryClan, Kingdom kingdom, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(0, explanations);

            if (mercenaryClan.IsSect)
            {
                Hero ruler = kingdom.RulingClan.Leader;
                float pietyGain = BannerKingsConfig.Instance.ReligionModel.CalculatePietyChange(ruler).ResultNumber;
                result.Add(mercenaryClan.CurrentTotalStrength * mercenaryClan.MercenaryAwardMultiplier / 2f, new TextObject("{=!}Military force of {CLAN}")
                .SetTextVariable("CLAN", mercenaryClan.Name));

                result.Add(pietyGain * 500f, new TextObject("{=!}Piety"));
            }

            return result;
        }

        public override float GetScoreOfMercenaryToJoinKingdom(Clan mercenaryClan, Kingdom kingdom) =>
            Settings.BannerKingsSettings.MercenaryContractsEnabled
                ? MercenaryJoinScore(mercenaryClan, kingdom).ResultNumber
                : base.GetScoreOfMercenaryToJoinKingdom(mercenaryClan, kingdom);

        public ExplainedNumber MercenaryJoinScore(Clan mercenaryClan, Kingdom kingdom, bool explanations = false)
        {
            if (mercenaryClan == Clan.PlayerClan) return new ExplainedNumber(0f, false);

            ExplainedNumber result = new ExplainedNumber(base.GetScoreOfMercenaryToJoinKingdom(mercenaryClan, kingdom), explanations);
            Religion mercenaryReligion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(mercenaryClan.Leader);
            Religion rulerReligion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(kingdom.RulingClan.Leader);

            if (mercenaryReligion != null && (rulerReligion == null || mercenaryReligion.GetStance(rulerReligion.Faith) == FaithStance.Tolerated))
            {
                if (mercenaryClan.IsSect) result.Add(1000f, new TextObject("{=!}Shared faith"));
                else if (!mercenaryClan.IsOutlaw) result.Add(400f, new TextObject("{=!}Shared faith"));

                Utils.Helpers.ApplyPerk(BKPerks.Instance.TheologySect, kingdom.RulingClan.Leader, ref result);
            }

            if (!mercenaryClan.IsOutlaw)
            {
                if (mercenaryClan.Culture == kingdom.Culture)
                {
                    result.Add(250f, GameTexts.FindText("str_culture"));
                }
            }

            float relationsFactor = 5f;
            if (mercenaryClan.IsOutlaw) relationsFactor = 7f;
            else if (mercenaryClan.IsSect) relationsFactor = 2.5f;

            result.Add(MathF.Max(mercenaryClan.Leader.GetRelation(kingdom.RulingClan.Leader), 0) * relationsFactor,
                new TextObject("{=nnYfQnWv}{HERO1}`s opinion of {HERO2}")
                .SetTextVariable("HERO1", mercenaryClan.Leader.Name)
                .SetTextVariable("HERO2", kingdom.RulingClan.Leader.Name));
            return result;
        }

        public override float GetScoreOfMercenaryToLeaveKingdom(Clan mercenaryClan, Kingdom kingdom)
        {
            if (!Settings.BannerKingsSettings.MercenaryContractsEnabled)
                return base.GetScoreOfMercenaryToLeaveKingdom(mercenaryClan, kingdom);
            float leave = MercenaryLeaveScore(mercenaryClan, kingdom).ResultNumber;
            return leave;
        }

        public override ExplainedNumber MercenaryLeaveScore(Clan mercenaryClan, Kingdom kingdom, bool explanations = false)
        {
            float num = 0.005f * MathF.Min(200f, mercenaryClan.LastFactionChangeTime.ElapsedDaysUntilNow);
            ExplainedNumber result = new ExplainedNumber(10000f * num - 5000f, explanations);
            MercenaryCareer career = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKMercenaryCareerBehavior>()
                .GetCareer(mercenaryClan);

            if (career != null)
            {
                if (career.Kingdom == kingdom && career.HasActiveContractTerm)
                    result.AddFactor(-0.8f, new TextObject("{=!}Contract due date"));

                Religion mercenaryReligion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(mercenaryClan.Leader);
                Religion rulerReligion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(kingdom.RulingClan.Leader);

                if (mercenaryReligion != null && (rulerReligion == null || mercenaryReligion.GetStance(rulerReligion.Faith) != FaithStance.Tolerated))
                {
                    if (mercenaryClan.IsSect) result.Add(1000f, new TextObject("{=!}Faith differences"));
                    else if (!mercenaryClan.IsOutlaw)
                    {
                        if (rulerReligion == null || mercenaryReligion.GetStance(rulerReligion.Faith) == FaithStance.Untolerated)
                            result.Add(150f, new TextObject("{=!}Faith differences"));
                        else result.Add(350f, new TextObject("{=!}Faith differences"));
                    }
                }

                if (!mercenaryClan.IsOutlaw)
                {
                    if (mercenaryClan.Culture != kingdom.Culture)
                    {
                        result.Add(100f, GameTexts.FindText("str_culture"));
                    }
                }

                float relationsFactor = 5f;
                if (mercenaryClan.IsOutlaw) relationsFactor = 7f;
                else if (mercenaryClan.IsSect) relationsFactor = 2.5f;

                result.Add(MathF.Min(mercenaryClan.Leader.GetRelation(kingdom.RulingClan.Leader), 0) * relationsFactor,
                    new TextObject("{=nnYfQnWv}{HERO1}`s opinion of {HERO2}")
                    .SetTextVariable("HERO1", mercenaryClan.Leader.Name)
                    .SetTextVariable("HERO2", kingdom.RulingClan.Leader.Name));
            }
            
            return result;
        }

        public override ExplainedNumber CalculateHeroFiefScore(Settlement settlement, Hero annexing, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(0f, explanations);
            Clan clan = annexing.Clan;

            /*if (BannerKingsConfig.Instance.ReligionsManager.HasBlessing(annexing, DefaultDivinities.Instance.AseraMain))
            {
                result.AddFactor(0.2f, DefaultDivinities.Instance.AseraMain.Name);
            }*/

            if (settlement.Owner == annexing)
            {
                result.Add(150f, new TextObject("{=CfiavKU4}{HERO} is the established owner of {FIEF}")
                    .SetTextVariable("HERO", clan.Leader.Name)
                    .SetTextVariable("FIEF", settlement.Name));
            }

            FeudalTitle title = BannerKingsConfig.Instance.TitleManager.GetTitle(settlement);
            if (title != null)
            {
                if (title.deJure == clan.Leader)
                {
                    result.Add(400f, new TextObject("{=OQmLP0qp}{HERO} is de jure holder of {TITLE}")
                        .SetTextVariable("HERO", clan.Leader.Name)
                        .SetTextVariable("TITLE", title.FullName));
                }
                else if (title.HeroHasValidClaim(clan.Leader))
                {
                    result.Add(250f, new TextObject("{=FUyGdaRm}{HERO} is a legal claimant of {TITLE}")
                       .SetTextVariable("HERO", clan.Leader.Name)
                       .SetTextVariable("TITLE", title.FullName));
                }
            }

            FeudalTitle sovereign = BannerKingsConfig.Instance.TitleManager.GetSovereignTitle(annexing.Clan.Kingdom);
            if (sovereign != null)
            {
                if (sovereign.Contract.HasContractAspect(DefaultContractAspects.Instance.ConquestMight))
                {
                    if (settlement.Town != null)
                    {
                        if (clan == settlement.Town.LastCapturedBy)
                        {
                            result.Add(1000f, new TextObject("{=sAb8WSFG}Last conquered by {CLAN} ({LAW})")
                                .SetTextVariable("CLAN", clan.Name)
                                .SetTextVariable("LAW", DefaultContractAspects.Instance.ConquestMight.Name));
                        }
                    }
                }
                else if (sovereign.Contract.HasContractAspect(DefaultContractAspects.Instance.ConquestClaim))
                {
                    if (title != null)
                    {
                        if (title.deJure == clan.Leader)
                        {
                            result.Add(1000f, new TextObject("{=OQmLP0qp}{HERO} is de jure holder of {TITLE} ({LAW})")
                                .SetTextVariable("HERO", clan.Leader.Name)
                                .SetTextVariable("TITLE", title.FullName)
                                .SetTextVariable("LAW", DefaultContractAspects.Instance.ConquestClaim.Name));
                        }
                        else if (title.HeroHasValidClaim(clan.Leader))
                        {
                            result.Add(500f, new TextObject("{=Tk8HfVjp}{HERO} is a claimant of {TITLE} ({LAW})")
                                .SetTextVariable("HERO", clan.Leader.Name)
                                .SetTextVariable("TITLE", title.FullName)
                                .SetTextVariable("LAW", DefaultContractAspects.Instance.ConquestClaim.Name));
                        }
                    }
                }
                else if (sovereign.Contract.HasContractAspect(DefaultContractAspects.Instance.ConquestDistributed))
                {
                    foreach (Settlement fief in clan.Settlements)
                    {
                        if (fief.IsTown) result.Add(-150f, new TextObject("{=ow8Bo8qm}Owns {FIEF} ({LAW})")
                            .SetTextVariable("FIEF", fief.Name)
                            .SetTextVariable("LAW", DefaultContractAspects.Instance.ConquestDistributed.Name));
                        else if (fief.IsCastle) result.Add(-75f, new TextObject("{=ow8Bo8qm}Owns {FIEF} ({LAW})")
                            .SetTextVariable("FIEF", fief.Name)
                            .SetTextVariable("LAW", DefaultContractAspects.Instance.ConquestDistributed.Name));
                        else if (fief.IsVillage && fief.Village.GetActualOwner() == annexing)
                            result.Add(-30f, new TextObject("{=ow8Bo8qm}Owns {FIEF} ({LAW})")
                            .SetTextVariable("FIEF", fief.Name)
                            .SetTextVariable("LAW", DefaultContractAspects.Instance.ConquestDistributed.Name));
                    }
                }
            }

            var limit = BannerKingsConfig.Instance.StabilityModel.CalculateDemesneLimit(clan.Leader).ResultNumber;
            var current = BannerKingsConfig.Instance.StabilityModel.CalculateCurrentDemesne(clan).ResultNumber;
            float factor = current / limit;
            result.Add(500f * (1f - factor), new TextObject("{=P7tvtWh6}Current Demesne Limit {CURRENT}/{LIMIT}")
                .SetTextVariable("CURRENT", current.ToString("0.0"))
                .SetTextVariable("LIMIT", limit.ToString("0.0")));

            return result;
        }

        public override void GetHeroesForEffectiveRelation(Hero hero1, Hero hero2, out Hero effectiveHero1, out Hero effectiveHero2)
        {
            effectiveHero1 = hero1;
            effectiveHero2 = hero2;

            if (effectiveHero1 == effectiveHero2 || effectiveHero1 == null || effectiveHero2 == null)
            {
                effectiveHero1 = ((hero1.Clan != null) ? hero1.Clan.Leader : hero1);
                effectiveHero2 = ((hero2.Clan != null) ? hero2.Clan.Leader : hero2);
                if (hero1 != null)
                {
                    if (effectiveHero1 == effectiveHero2 || (hero1.IsPlayerCompanion && hero2.IsHumanPlayerCharacter) || (hero1.IsPlayerCompanion && hero2.IsHumanPlayerCharacter))
                    {
                        effectiveHero1 = hero1;
                        effectiveHero2 = hero2;
                    }
                }
            }
        }

        public override ExplainedNumber WillJoinWar(IFaction attacker, IFaction defender, IFaction ally,
            DeclareWarAction.DeclareWarDetail detail, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(0, explanations);
            Clan allyClan = ally.IsClan ? (ally as Clan) : (ally as Kingdom).RulingClan;
            Clan defenderClan = defender.IsClan ? (defender as Clan) : (defender as Kingdom).RulingClan;

            if (ally.IsAtWarWith(attacker))
                result.Add(-1000f, new TextObject("{=LebeA6tg}Already at war with {FACTION}")
                    .SetTextVariable("FACTION", attacker.Name));

            float defenderRelation = allyClan.Leader.GetRelation(defenderClan.Leader);
            result.Add(defenderRelation * 0.2f, new TextObject("{=tB34b2ov}Relation"));

            float honor = allyClan.Leader.GetTraitLevel(DefaultTraits.Honor);
            result.Add(honor * 0.1f, new TextObject("{=0usOMAnM}{HERO}'s honor")
                .SetTextVariable("HERO", allyClan.Name));

            KingdomElection warSupport = new KingdomElection(new BKDeclareWarDecision(null, allyClan, attacker));
            result.Add(warSupport.GetLikelihoodForSponsor(allyClan), new TextObject("{=uXVMjfM9}War support in {ALLY}")
                .SetTextVariable("ALLY", ally.Name));

            /*War war = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKDiplomacyBehavior>().GetWar(attacker, defender);
            if (war != null)
            {
                if (war.CasusBelli == null)
                {
                    result.Add(-0.25f, new TextObject("{=nzbtmjPJ}Unjustified war"));
                }
            }
            else
            {
                result.Add(-0.25f, new TextObject("{=nzbtmjPJ}Unjustified war"));
            }

            if (detail == DeclareWarAction.DeclareWarDetail.CausedByPlayerHostility)
            {
                result.Add(-0.15f, new TextObject("{=Fxqpy1sE}War started by illegal aggression"));
            }*/

            return result;
        }

        public override ExplainedNumber GetPactInfluenceCost(Kingdom proposer, Kingdom proposed, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(0, explanations);
            float peace = GetScoreOfDeclaringPeace(proposed, proposer) / 2f;

            foreach (var clan in proposer.Clans)
            {
                if (clan == proposer.RulingClan || clan.IsUnderMercenaryService)
                {
                    continue;
                }

                float relation = clan.Leader.GetRelation(proposer.RulingClan.Leader) / 150f;
                //result.Add((100000f - peace) * MathF.Sqrt(years), clan.Name);
            }
           
            result.AddFactor(-peace / 100000f, new TextObject("{=hAAOEqaJ}Peace interest"));
            AddProposeDiplomacyCostEffects(proposer.Leader, ref result);
            // A diplomatic fee is never negative (see other fee models).
            result.LimitMin(0f);
            return result;
        }

        public override bool IsTruceAcceptable(Kingdom proposer, Kingdom proposed, bool explanations = false)
        {
            if (proposed == proposer) return false;
            
            float peace = GetScoreOfDeclaringPeace(proposed, proposer);
            return peace > 0;
        }

        public override bool WillAcceptTrade(Kingdom proposer, Kingdom proposed, bool explanations = false) => 
            GetTradeDesire(proposer, proposed, explanations).ResultNumber > 0f;

        public override ExplainedNumber GetTruceDenarCost(Kingdom proposer, Kingdom proposed, float years = 3f, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(0, explanations);
            if (!BothLed(proposer, proposed)) return result;
            float peace = GetScoreOfDeclaringPeace(proposed, proposer) / 2f;
            result.Add((100000f - peace) * MathF.Sqrt(years), new TextObject("{=PsRfxMEv}Truce duration"));

            float relation = proposed.RulingClan.Leader.GetRelation(proposer.RulingClan.Leader) / 150f;
            result.AddFactor(-relation, new TextObject("{=BlidMNGT}Relation"));

            // Floor at zero: when a war is hugely lopsided the peace term can
            // exceed the base and flip this fee negative. The offer is framed
            // as the proposer paying the proposed, so a negative value would
            // drain the recipient's (often the player's) gold. Never charge a
            // recipient who was promised a payment.
            result.LimitMin(0f);
            return result;
        }

        public override void AddAmicablePactDesireEffects(Kingdom proposer, Kingdom proposed, ref ExplainedNumber result, bool explanations = false)
        {
            if (!BothLed(proposer, proposed)) return;
            result.Add(proposer.RulingClan.Leader.GetTraitLevel(DefaultTraits.Honor) * 15f,
                new TextObject("{=vrm5pNf3}Honor of {HERO}")
                .SetTextVariable("HERO", proposer.RulingClan.Leader.Name));

            Utils.Helpers.ApplyTraitEffect(proposer.RulingClan.Leader, DefaultTraitEffects.Instance.HonorDiplomacy, ref result);
            Utils.Helpers.ApplyPerk(BKPerks.Instance.LordshipDiplomaticTies, proposer.Leader, ref result);
        }

        // Both realms must be LED — a non-eliminated kingdom can be momentarily
        // leaderless (RulingClan / Leader null) mid-succession, e.g. when a clan
        // leaves a realm to take another throne. Every desire/cost calc here
        // dereferences RulingClan.Leader, so a leaderless party would NRE. Callers
        // (AI diplomacy loop, daily Update, UI) treat a 0 result as "no deal".
        private static bool BothLed(Kingdom a, Kingdom b)
            => a != null && b != null && a != b
               && a.RulingClan?.Leader != null && b.RulingClan?.Leader != null;

        public override ExplainedNumber GetTradeDesire(Kingdom proposer, Kingdom proposed, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(0, explanations);
            if (!BothLed(proposer, proposed)) return result;
            result.Add(-50f, new TextObject("{=Gq5BnNiN}Reluctance"));

            result.Add(proposed.Leader.GetTraitLevel(DefaultTraits.Generosity) * 10f, 
                new TextObject("{=wMius2i9}{TITLE} of {NAME}")
                .SetTextVariable("TITLE", DefaultTraits.Generosity.Name)
                .SetTextVariable("NAME", proposed.Leader.Name));

            float relation = proposed.RulingClan.Leader.GetRelation(proposer.RulingClan.Leader);
            result.Add(relation / 3f, new TextObject("{=BlidMNGT}Relation"));

            AddAmicablePactDesireEffects(proposer, proposed, ref result, explanations);
            return result;
        }

        public override ExplainedNumber GetAllianceDesire(Kingdom proposer, Kingdom proposed, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(0, explanations);
            if (!BothLed(proposer, proposed)) return result;
            result.Add(-100f, new TextObject("{=Gq5BnNiN}Reluctance"));

            KingdomElection election = new KingdomElection(new BKDeclareWarDecision(null, proposed.RulingClan, proposer));
            result.Add((1f - election.GetLikelihoodForSponsor(proposed.RulingClan)) * 85f, new TextObject("{=04Smb5KQ}Peace support in {ALLY}")
                .SetTextVariable("ALLY", proposed.Name));

            float relation = proposed.RulingClan.Leader.GetRelation(proposer.RulingClan.Leader);
            result.Add(relation, new TextObject("{=BlidMNGT}Relation"));

            /* War possibleWar = new War(proposer, proposed, null, null);
            if (possibleWar.DefenderFront != null && possibleWar.AttackerFront != null)
            {
                float distance = TaleWorlds.CampaignSystem.Campaign.Current.Models.MapDistanceModel.GetDistance(possibleWar.DefenderFront.Settlement, possibleWar.AttackerFront.Settlement, false, false, MobileParty.NavigationType.All) * 2f;
                float factor = (TaleWorlds.CampaignSystem.Campaign.Current.GetAverageDistanceBetweenClosestTwoTownsWithNavigationType(MobileParty.NavigationType.All) / distance) - 0.5f;
                result.AddFactor(factor, new TextObject("{=fiHYU8X3}Distance between realms"));
            }*/
                
            if (proposed.RulingClan.Leader.Culture == proposer.RulingClan.Leader.Culture)
            {
                result.Add(10f, new TextObject("{=qR61PqMa}Shared culture"));
            }

            Religion proposerReligion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(proposer.RulingClan.Leader);
            if (proposerReligion != null)
            {
                Religion proposedReligion = BannerKingsConfig.Instance.ReligionsManager.GetHeroReligion(proposed.RulingClan.Leader);
                if (proposedReligion != null)
                {
                    if (proposerReligion == proposedReligion)
                    {
                        result.Add(25f, new TextObject("{=Pcy4iFnT}Shared faith"));
                    }
                    else
                    {
                        FaithStance faithStance = proposedReligion.GetStance(proposerReligion.Faith);
                        if (faithStance != FaithStance.Tolerated)
                        {
                            result.Add(faithStance == FaithStance.Untolerated ? -20f : -50f, new TextObject("Faith differences"));
                        }
                    }
                }
            }

            AddAmicablePactDesireEffects(proposer, proposed, ref result, explanations);
            return result;
        }

        public override bool WillAcceptAlliance(Kingdom proposer, Kingdom proposed) => GetAllianceDesire(proposer, proposed).ResultNumber > 0f;

        public override ExplainedNumber GetAllianceDenarCost(Kingdom proposer, Kingdom proposed, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(0, explanations);
            float peace = GetScoreOfDeclaringPeace(proposed, proposer) / 2f;
            result.Add((100000f), new TextObject("{=PsRfxMEv}Truce duration"));

            float income = 0f;
            foreach (Clan clan in proposer.Clans)
            {
                income += BannerKingsConfig.Instance.ClanFinanceModel.CalculateClanIncome(clan).ResultNumber;
            }

            result.Add(income, new TextObject("{=PsRfxMEv}Truce duration"));

            result.Add(proposed.CurrentTotalStrength * 20f, new TextObject("{=PsRfxMEv}Truce duration"));

            float relation = proposed.RulingClan.Leader.GetRelation(proposer.RulingClan.Leader) / 150f;
            result.AddFactor(-relation, new TextObject("{=BlidMNGT}Relation"));

            // Floor at zero: when a war is hugely lopsided the peace term can
            // exceed the base and flip this fee negative. The offer is framed
            // as the proposer paying the proposed, so a negative value would
            // drain the recipient's (often the player's) gold. Never charge a
            // recipient who was promised a payment.
            result.LimitMin(0f);
            return result;
        }

        public override ExplainedNumber GetTradePactInfluenceCost(Kingdom proposer, Kingdom proposed, bool explanations = false)
        {
            ExplainedNumber result = new ExplainedNumber(100, explanations);
            foreach (var fief in proposer.Fiefs)
            {
                if (fief.IsTown && fief.OwnerClan != proposer.RulingClan)
                {
                    result.Add(BannerKingsConfig.Instance.InfluenceModel.CalculateSettlementInfluence(fief.Settlement,
                        BannerKingsConfig.Instance.PopulationManager.GetPopData(fief.Settlement)).ResultNumber,
                        fief.Name);
                }
            }

            float cap = BannerKingsConfig.Instance.InfluenceModel.CalculateInfluenceCap(proposer.RulingClan).ResultNumber;
            result.Add(cap, new TextObject("{=1RD1OWYP}Influence limit of {CLAN}")
                .SetTextVariable("CLAN", proposer.RulingClan.Name));

            float peace = GetScoreOfDeclaringPeace(proposed, proposer);
            result.AddFactor(peace / -60000f, new TextObject("{=hAAOEqaJ}Peace interest"));
            AddProposeDiplomacyCostEffects(proposer.Leader, ref result);
            // A diplomatic fee is never negative (see other fee models).
            result.LimitMin(0f);
            return result;
        }

        public override float GetScoreOfDeclaringWar(IFaction factionDeclaresWar, IFaction factionDeclaredWar, Clan evaluatingClan, out TextObject warReason, bool includeReason = false)
        {
            return GetScoreOfDeclaringWar(factionDeclaresWar, factionDeclaredWar, (IFaction)evaluatingClan, out warReason, null).ResultNumber * 10f;
        }

        // v1.9.11.0 — THE reason AI kingdoms stopped declaring war (user report:
        // zero wars + zero truces across a multi-year campaign; diplomacy screen
        // showed "war support 100%" yet a war-score tooltip of ~-4839).
        //
        // BK replaces vanilla's entire war/peace scoring with its OWN scale:
        // GetScoreOfDeclaringWar/Peace return small BK-scale numbers (×10), centred
        // on 0 — negative = don't, positive = do. But BK never overrode this
        // threshold, so it stayed at vanilla's default
        // GetValueOfSettlementsForFaction(target)/6 — tens of thousands of points,
        // calibrated to vanilla's prize-proportional benefit score (which BK threw
        // away). KingdomDecisionProposalBehavior.GetRandomWarDecision gates on
        // `DeclareWarBarterable.GetValueForFaction(clan) < GetDecisionMakingThreshold`
        // and returns null below it — so BK's small scores NEVER cleared the bar and
        // every AI war proposal was discarded before it could be voted on. (The
        // "war support %" the player sees is a separate likelihood path that doesn't
        // consult this threshold, hence the 100%-support-but-no-war disconnect.)
        //
        // On BK's scale the correct cut is 0: propose war when net appetite is
        // positive. The war-appetite calibration lives in GetScoreOfDeclaringWar.
        public override float GetDecisionMakingThreshold(IFaction consideringFaction)
        {
            return 0f;
        }

        public override float GetScoreOfDeclaringPeace(IFaction factionDeclaresPeace, IFaction factionDeclaredPeace)
        {
            TextObject peaceReason;
            float warScore = GetScoreOfDeclaringWar(factionDeclaresPeace,
                factionDeclaredPeace, factionDeclaresPeace, out peaceReason, null).ResultNumber;
            ExplainedNumber result = new ExplainedNumber(-warScore);

            War war = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKDiplomacyBehavior>().GetWar(factionDeclaresPeace, factionDeclaredPeace);
            if (war != null)
            {
                // v1.9.33.6 — the "forever wars" fix. Two things were wrong here.
                //
                // 1) SIGN. The old code did AddFactor(fatigue) on the base
                //    (-warScore), i.e. multiplied it by (1 + fatigue). When a
                //    faction still wanted the war (base negative) that made peace
                //    LESS likely the more exhausted it got — and it CANCELLED the
                //    fatigue term already inside GetScoreOfDeclaringWar (see the
                //    "Fatigue over this war" term ~line 1236: scale × -2 ×
                //    fatigue), which was trying to wind the war down. Net effect:
                //    winning-but-tired factions never sued for peace.
                // 2) FACTION. It read Hero.MainHero.MapFaction, so every
                //    AI-vs-AI peace score used the PLAYER's fatigue.
                //
                // -warScore already carries the deciding faction's fatigue push
                // (via that inner term), but that inner ×2 is deliberately held
                // down so residual fatigue doesn't suppress NEW war declarations
                // (see the comment at its site). Peace wants a little MORE fatigue
                // sensitivity than war-declaration does, so add a small ADDITIVE
                // peace-only booster on top — enough to push a maxed-out war
                // clearly past the peace threshold, which the inner term alone
                // only brings to the cusp. This STACKS on the inner ×2; tune the
                // two together. Fatigue ∈ [0,1] (0 = fresh, 1 = spent).
                float fatigue = BannerKingsConfig.Instance.WarModel.CalculateFatigue(war, factionDeclaresPeace, false).ResultNumber;
                result.Add(fatigue * MathF.Max(MathF.Abs(warScore), 600f) * 0.75f);
            }

            return result.ResultNumber * 10f;
        }

        public float CalculateThreatFactor(IFaction attacker, IFaction threat)
        {
            if (attacker == null || threat == null) return ComputeThreatFactor(attacker, threat);
            EnsurePairCacheDay();
            return _threatFactorCache.GetOrAdd((attacker, threat), k => ComputeThreatFactor(k.Item1, k.Item2));
        }

        private float ComputeThreatFactor(IFaction attacker, IFaction threat)
        {
            float totalThreat = 0f;
            foreach (Kingdom k in Kingdom.All)
            {
                if (k != attacker && k != threat)
                {
                    totalThreat += k.CurrentTotalStrength;
                }
            }

            if (totalThreat <= 0f) return 0f;
            return threat.CurrentTotalStrength / totalThreat;
        }

        public override ExplainedNumber GetScoreOfDeclaringWar(IFaction factionDeclaresWar, IFaction factionDeclaredWar, IFaction evaluatingClan,
           out TextObject warReason, CasusBelli casusBelli = null, bool explanations = false)
        {
            warReason = TextObject.GetEmpty();

            // Serve the memoised score for the non-explanations path. See
            // _warScoreCache above — this is the kingdom-screen freeze fix.
            ValueTuple<IFaction, IFaction, IFaction, CasusBelli> scoreKey = default;
            bool useCache = !explanations;
            if (useCache)
            {
                scoreKey = (factionDeclaresWar, factionDeclaredWar, evaluatingClan, casusBelli);
                lock (_warScoreCacheLock)
                {
                    int day = (int)CampaignTime.Now.ToDays;
                    if (day != _warScoreCacheDay)
                    {
                        _warScoreCache.Clear();
                        _warScoreCacheDay = day;
                    }

                    if (_warScoreCache.TryGetValue(scoreKey, out float cachedScore))
                    {
                        return new ExplainedNumber(cachedScore, false);
                    }
                }
            }

            var result = new ExplainedNumber(0f, explanations);
            result.LimitMin(-50000f);
            result.LimitMax(50000f);

            if (factionDeclaresWar.MapFaction == factionDeclaredWar.MapFaction)
            {
                // Was: returning a non-explained number, breaking tooltip
                // determinism for callers that requested explanations.
                return new ExplainedNumber(-50000f, explanations,
                    new TextObject("{=BKsameFaction}Same faction"));
            }

            float baseNumber = 0f;
            // v1.9.11.0 — scale: the points-per-unit magnitude every strategic
            // term is multiplied by. Declared here (outer scope) so it spans the
            // post-diplomacy strategic block too; assigned its floored value once
            // baseNumber is known. Stays 0 for non-kingdom pairs, preserving the
            // previous Abs(0)=0 (strategic terms inert) behaviour for those.
            float scale = 0f;

            WarStats attackerStats = CalculateWarStats(factionDeclaresWar, factionDeclaredWar);
            float attackerScore = attackerStats.Strength + attackerStats.ValueOfSettlements - (attackerStats.TotalStrengthOfEnemies * 1.25f);

            if (factionDeclaredWar.IsKingdomFaction && factionDeclaresWar.IsKingdomFaction)
            {
                var attackerKingdom = (Kingdom)factionDeclaresWar;
                var defenderKingdom = (Kingdom)factionDeclaredWar;

                TextObject reason;
                bool warAllowed = TaleWorlds.CampaignSystem.Campaign.Current.Models.KingdomDecisionPermissionModel
                    .IsWarDecisionAllowedBetweenKingdoms(attackerKingdom, defenderKingdom, out reason);
                if (!warAllowed)
                {
                    return new ExplainedNumber(-50000f, explanations, reason);
                }
   
                KingdomDiplomacy diplomacy = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKDiplomacyBehavior>().GetKingdomDiplomacy(attackerKingdom);
                if (diplomacy != null)
                {
                    if (casusBelli == null)
                    {
                        List<CasusBelli> justifications = diplomacy.GetAvailableCasusBelli(defenderKingdom);
                        foreach (CasusBelli justification in justifications)
                        {
                            float num = justification.DeclareWarScore / justifications.Count;
                            result.Add(num, new TextObject("{=onUOp8WF}{CASUS} justification")
                                .SetTextVariable("CASUS", justification.Name));
                            GetPersonalityCasusBelliEffect(ref result, num, evaluatingClan, justification);
                        }

                        if (justifications.Count == 0)
                        {
                            // v1.9.10.42 — was -2000. Every downstream
                            // strategic term scales by Abs(baseNumber),
                            // so a -2000 baseline made the existing-war
                            // penalty (-Abs(base) × ~2 per other enemy)
                            // alone ~ -4000+ — second-front wars were
                            // mathematically impossible without a CB,
                            // and most kingdom pairs have no CB available
                            // in mid-campaign. -500 keeps the no-CB
                            // discount real but doesn't crush every
                            // strategic factor by sheer magnitude.
                            //
                            // v1.9.11.0 — -500 → -200. With the strategic-scale
                            // floor below (scale = Max(Abs(base), 600)), a -500
                            // penalty still buried every opportunistic no-CB war
                            // (strategic sum rarely exceeds ~0.7 → 600×0.7=420 <
                            // 500). -200 lets a clear strategic edge (strong vs
                            // weak/isolated neighbour) carry an unjustified war
                            // positive, while equals or attacking-up stay
                            // negative. CB wars are unaffected (they set a
                            // positive baseNumber instead of this penalty).
                            result.Add(-200f, new TextObject("{=!}No war justifications"));
                        }
                    }
                    else
                    {
                        float num = casusBelli.DeclareWarScore * 2f;
                        result.Add(num, new TextObject("{=onUOp8WF}{CASUS} justification")
                            .SetTextVariable("CASUS", casusBelli.Name));
                        GetPersonalityCasusBelliEffect(ref result, num, evaluatingClan, casusBelli);
                    }

                    // ResultNumber, not BaseNumber. result was built as
                    // new ExplainedNumber(0f); ExplainedNumber.BaseNumber
                    // returns the ctor arg (0) and Add() never mutates it —
                    // so BaseNumber here is permanently 0. Every strategic
                    // term below scales by Abs(baseNumber); with baseNumber=0
                    // the whole strategic model (threat, strength, fiefs,
                    // relations, fatigue) zeroed out, leaving only the raw
                    // casus-belli score. A no-CB target then sat at a flat
                    // -2000 nothing could lift, so the AI only ever declared
                    // war on the rare roll of a CB-eligible neighbour.
                    baseNumber = result.ResultNumber;

                    // v1.9.11.0 — strategic-factor scale. Every strategic term
                    // below is a dimensionless ratio (threat share, strength
                    // ratio, fief ratio, fatigue) turned into score points by
                    // multiplying a magnitude. That magnitude used to be
                    // Abs(baseNumber) directly: with no casus belli, baseNumber is
                    // a flat negative penalty, so the strategic terms were scaled
                    // by the penalty's own size and could never sum past it — an
                    // opportunistic war was mathematically impossible without a CB.
                    // Floor the scale so strategic merit has a real, CB-independent
                    // voice; a strong justification (large positive baseNumber)
                    // still scales the strategic terms up further.
                    scale = MathF.Max(baseNumber < 0f ? -baseNumber : baseNumber, 600f);

                    // Trade pact discourages war by 25% of the score so far.
                    // Must run after baseNumber is set — when this Add() sat
                    // above the casus-belli block, baseNumber was still 0 and
                    // the penalty never applied.
                    if (diplomacy.HasTradePact(defenderKingdom))
                    {
                        result.Add(scale * -0.25f, new TextObject("{=DPK2KdUk}Trade pact between both realms"));
                    }

                    result.Add(scale * -diplomacy.Fatigue, new TextObject("{=Rdmm1Kmh}General war fatigue of {FACTION}")
                        .SetTextVariable("FACTION", diplomacy.Kingdom.Name));
                }

                foreach (Kingdom enemyKingdom in FactionHelper.GetEnemyKingdoms(attackerKingdom))
                {
                    if (enemyKingdom != attackerKingdom && enemyKingdom != defenderKingdom)
                    {
                        WarStats enemyStats = CalculateWarStats(factionDeclaresWar, enemyKingdom);
                        float enemyScore = enemyStats.Strength + enemyStats.ValueOfSettlements - (enemyStats.TotalStrengthOfEnemies * 1.25f);
                        // v1.9.10.42 — was `f = 2 - (attacker/enemy×5)`,
                        // typically 1.6-2.0 per existing enemy. Combined
                        // with the no-CB baseline this made any third
                        // war (or even second against an even-strength
                        // foe) infeasible. New formula `clamp(1 - ..., 0.25, 1)`
                        // halves the worst-case penalty while still
                        // making strong kingdoms pay SOMETHING per open
                        // front (0.25 floor) so the dominant power
                        // doesn't stack 4 simultaneous wars at zero cost.
                        float f = MathF.Clamp(1f - (attackerScore / (enemyScore * 5f)), 0.25f, 1f);
                        result.Add(-scale * f, new TextObject("{=epNrP2AT}Existing war with {FACTION}")
                        .SetTextVariable("FACTION", enemyKingdom.Name));
                    }
                }
            }

            // Tribute system removed in 1.3.x (GetDailyTributePaid removed from StanceLink)

            StanceLink stance = factionDeclaresWar.GetStanceWith(factionDeclaredWar);
            /*int tribute = stance.GetDailyTributePaid(factionDeclaredWar);
            if (tribute > 0)
            {
                result.Add(-10000f, new TextObject("{=ZtL0fh80}{FACTION} is paying us tribute")
                    .SetTextVariable("FACTION", factionDeclaredWar.Name));
            }
            else if (tribute < 0)
            {
                result.Add(baseNumber * 0.3f, new TextObject("{=tvtoXveu}We are paying tribute to {FACTION}")
                    .SetTextVariable("FACTION", factionDeclaredWar.Name));
            }*/


            if (factionDeclaresWar.Fiefs.Count == 1 || factionDeclaredWar.CurrentTotalStrength >= factionDeclaresWar.CurrentTotalStrength * 1.4f)
            {
                result.Add(-scale * 1.2f, new TextObject("{=fvd0nAa3}Defensive stance against {FACTION}")
                    .SetTextVariable("FACTION", factionDeclaredWar.Name));
            }

            if (evaluatingClan != null)
            {
                float relations = evaluatingClan.Leader.GetRelation(factionDeclaredWar.Leader);
                result.Add(scale * (-relations / 100f), new TextObject("{=nnYfQnWv}{HERO1}`s opinion of {HERO2}")
                    .SetTextVariable("HERO1", evaluatingClan.Leader.Name)
                .SetTextVariable("HERO2", factionDeclaredWar.Leader.Name));
            }

            float threatFactor = CalculateThreatFactor(factionDeclaresWar, factionDeclaredWar);
            result.Add(scale * threatFactor * 2f, new TextObject("{=ew3Ga8Lu}{THREAT}% threat relative to possible enemies")
                .SetTextVariable("THREAT", (threatFactor * 100f).ToString("0.0")));

            float attackerStrength = factionDeclaresWar.CurrentTotalStrength;
            float defenderStrength = factionDeclaredWar.CurrentTotalStrength;
            foreach (IFaction ally in factionDeclaredWar.GetAllies())
            {
                defenderStrength += ally.CurrentTotalStrength / 2f;
            }

            float strengthFactor = defenderStrength > 0f ? (attackerStrength / defenderStrength) - 1f : 0f;
            result.Add(scale * MathF.Clamp(strengthFactor * 0.6f, -2f, 0.5f), new TextObject("{=KcLdYKrY}Difference in strength"));

            /*if (factionDeclaredWar.Fiefs.Count < factionDeclaresWar.Fiefs.Count / 2f)
            {
                float fiefFactor = factionDeclaredWar.Fiefs.Count / factionDeclaresWar.Fiefs.Count;
                result.Add(-scale * (2f - fiefFactor), new TextObject("{=SRN3KdjF}Unworthy opponent"));
            }*/

            if (defenderStrength >= attackerStrength * 1.5f)
            {
                result.Add(scale * MathF.Clamp(strengthFactor * 0.5f, -5f, -0.4f), new TextObject("{=Z7AW5i79}Enemy significantly stronger"));
            }

            float attackerFiefs = factionDeclaresWar.Fiefs.Count;
            float defenderFiefs = factionDeclaredWar.Fiefs.Count;

            if (attackerFiefs == 1 || attackerFiefs == 2)
            {
                if (defenderFiefs > attackerFiefs)
                {
                    // -Abs(baseNumber): a flat penalty, consistent with every
                    // sibling term. Was -baseNumber, which inverts to a bonus
                    // when baseNumber is negative (the no-casus-belli case).
                    result.Add(-scale, new TextObject("{=7ix3cKGX}{FACTION} should defend its few fiefs rather than attacking")
                        .SetTextVariable("FACTION", factionDeclaresWar.Name));
                }
            }

            float fiefsFactor = defenderFiefs > 0f ? (attackerFiefs / defenderFiefs) - 1f : 0f;
            result.Add(scale * MathF.Clamp(fiefsFactor * 0.1f, -2f, 2f), new TextObject("{=MvV0HUdo}Difference in controlled fiefs"));

            if (defenderFiefs >= attackerFiefs * 2f)
                result.Add(-scale, new TextObject("{=bwVkTDdv}{FACTION1} controls more than twice the fiefs than {FACTION2}")
                    .SetTextVariable("FACTION1", factionDeclaredWar.Name)
                    .SetTextVariable("FACTION2", factionDeclaresWar.Name));

            War war = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKDiplomacyBehavior>().GetWar(factionDeclaredWar, factionDeclaresWar);
            if (war != null)
            {
                // BK used to add a flat +50000 "Recently started war" here.
                // GetScoreOfDeclaringPeace negates this score, so the term
                // pinned peace at ~-500000 for any war under a year old — no
                // game-start war could ever end. Removed: vanilla war scoring
                // decides when a war is ripe for peace.
                float totalWarScore = war.TotalWarScore.ResultNumber;
                float score = totalWarScore != 0f ? MathF.Clamp(war.CalculateWarScore(war.Attacker, false).ResultNumber /
                    totalWarScore, -1f, 1f) * 2f : 0f;
                result.Add(scale * (war.Attacker == factionDeclaresWar ? -score : score));

                // v1.9.10.42 — was × 4. Same logic as the per-existing-
                // war softening: fatigue × 4 + casus-belli amplification
                // was making any war past ~10% fatigue feel like the
                // worst possible idea to the AI, so kingdoms wound down
                // their existing wars and then sat at peace indefinitely
                // because the residual fatigue still discouraged
                // declaring new ones. × 2 still discourages multi-front
                // dogpile but lets fresh wars start.
                float fatigue = BannerKingsConfig.Instance.WarModel.CalculateFatigue(war, factionDeclaresWar).ResultNumber * 2f;
                result.Add(scale * -fatigue, new TextObject("{=Nxrd7yym}Fatigue over this war"));
            }
            else
            {
                if (stance.IsAtWar)
                {
                    bool isInAllyWar = false;
                    foreach (IFaction ally in factionDeclaresWar.GetAllies())
                    {
                        // Was: dereferenced `war.X` here even though the
                        // outer `if (war != null)` already failed — every
                        // reference inside this loop must use `allyWar`.
                        // The original code NRE'd whenever a stance
                        // resolved as in-war via an ally rather than a
                        // direct War record.
                        War allyWar = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKDiplomacyBehavior>().GetAllyWar(ally, factionDeclaredWar, factionDeclaresWar);
                        if (allyWar != null)
                        {
                            isInAllyWar = true;
                            // No +50000 "Recently started war" lock — see the
                            // direct-war branch above.
                            float totalAlly = allyWar.TotalWarScore.ResultNumber;
                            float score = totalAlly != 0f
                                ? MathF.Clamp(allyWar.CalculateWarScore(allyWar.Attacker, false).ResultNumber / totalAlly, -1f, 1f) * 2f
                                : 0f;
                            result.Add(scale * (allyWar.Attacker == factionDeclaresWar ? -score : score));

                            float fatigue = BannerKingsConfig.Instance.WarModel.CalculateFatigue(allyWar, factionDeclaresWar).ResultNumber * 2f;
                            result.Add(scale * -fatigue, new TextObject("{=Nxrd7yym}Fatigue over this war"));
                        }
                    }
                }
                else
                {
                    ValueTuple<Settlement, Settlement> border = GetBorder(factionDeclaresWar, factionDeclaredWar);
                    if (border.Item1 != null && border.Item2 != null)
                    {
                        // Euclidean distance of the (Euclidean-chosen) border pair —
                        // no native pathfind. Consistent with ComputeBorder above and
                        // hang-free; this is a war-score weighting term, not a metric.
                        float distance = border.Item1.GetPosition2D.Distance(border.Item2.GetPosition2D);
                        if (distance <= 0f) distance = 1f;
                        float factor = (TaleWorlds.CampaignSystem.Campaign.Current.GetAverageDistanceBetweenClosestTwoTownsWithNavigationType(MobileParty.NavigationType.All) / distance) - 1f;
                        float baseAbs = scale;
                        result.Add(MathF.Clamp(baseAbs * factor * 2f, baseAbs * -2f, 0f), new TextObject("{=fiHYU8X3}Distance between realms"));
                    }
                }

                //WarStats enemyStats = CalculateWarStats(factionDeclaresWar, enemyKingdom);
                //float enemyScore = enemyStats.Strength + enemyStats.ValueOfSettlements - (enemyStats.TotalStrengthOfEnemies * 1.25f);
            }

            if (evaluatingClan != null && evaluatingClan is Clan)
            {
                Clan evaluating = (Clan)evaluatingClan;
                Hero leader = evaluating.Leader;
                float traits = leader.GetTraitLevel(DefaultTraits.Valor) - leader.GetTraitLevel(DefaultTraits.Mercy) +
                    leader.GetTraitLevel(BKTraits.Instance.AptitudeViolence);
                result.Add(scale * (traits / 4f));

                float enemies = 1f;
                if (evaluating.Kingdom != null) enemies += FactionHelper.GetEnemyKingdoms(evaluating.Kingdom).Count();

                int gold = (int)(leader.Gold / enemies);
                // baseNumber, not result.BaseNumber — same always-0 trap as
                // line 903. With result.BaseNumber this gold penalty was dead.
                if (gold < 50000)
                {
                    result.Add(scale * -0.8f, new TextObject("{=BKwarGoldLow}{HERO} cannot afford a war")
                        .SetTextVariable("HERO", leader.Name));
                }
                else if (gold < 100000)
                {
                    result.Add(scale * -0.4f, new TextObject("{=BKwarGoldLow}{HERO} cannot afford a war")
                        .SetTextVariable("HERO", leader.Name));
                }
            }

            /*WarStats defenderStats = CalculateWarStats(factionDeclaredWar, factionDeclaresWar);
            float defenderScore = defenderStats.Strength + defenderStats.ValueOfSettlements - (defenderStats.TotalStrengthOfEnemies * 1.25f);
            float scoreProportion = (attackerScore / defenderScore) - 1f;
            result.AddFactor(scoreProportion);*/

            if (useCache)
            {
                lock (_warScoreCacheLock)
                {
                    _warScoreCache[scoreKey] = result.ResultNumber;
                }
            }

            return result;
        }

        private ValueTuple<Settlement, Settlement> GetBorder(IFaction faction1, IFaction faction2)
        {
            if (faction1 == null || faction2 == null) return ComputeBorder(faction1, faction2);
            EnsurePairCacheDay();
            return _borderCache.GetOrAdd((faction1, faction2), k => ComputeBorder(k.Item1, k.Item2));
        }

        private ValueTuple<Settlement, Settlement> ComputeBorder(IFaction faction1, IFaction faction2)
        {
            float distance = float.MaxValue;
            Settlement border1 = null;
            Settlement border2 = null;
            // Euclidean min-pair instead of an O(fiefs1×fiefs2) navmesh GetDistance
            // sweep. The geometrically-closest fief pair IS the border, and
            // straight-line distance identifies it just as well — without the
            // per-pair native pathfind that both dominated the loop's cost and
            // could wedge the campaign thread on a degenerate fief face. (Result
            // is cached per pair per day; consumers want the border pair, not an
            // exact navmesh metric.)
            foreach (Town fief1 in faction1.Fiefs)
            {
                var p1 = fief1.Settlement.GetPosition2D;
                foreach (Town fief2 in faction2.Fiefs)
                {
                    float d = p1.Distance(fief2.Settlement.GetPosition2D);
                    if (d < distance)
                    {
                        border1 = fief1.Settlement;
                        border2 = fief2.Settlement;
                        distance = d;
                    }
                }
            }

            return new (border1, border2);
        }

        private void GetPersonalityCasusBelliEffect(ref ExplainedNumber result, float baseResult, IFaction evaluation, CasusBelli casusBelli)
        {
            if (evaluation != null && evaluation.IsClan)
            {
                Hero leader = evaluation.Leader;
                foreach (TraitObject trait in BKTraits.Instance.PersonalityTraits.Concat(BKTraits.Instance.PoliticalTraits))
                {
                    float factor = casusBelli.GetTraitWeight(trait);
                    float level = leader.GetTraitLevel(trait);
                    result.Add(baseResult * factor * level, new TextObject("{=fLSny0R8}{HERO}'s {TRAIT} personality")
                        .SetTextVariable("HERO", leader.Name)
                        .SetTextVariable("TRAIT", trait.Name));
                }
            }
        }

        private WarStats CalculateWarStats(IFaction faction, IFaction targetFaction)
        {
            if (faction == null) return ComputeWarStats(faction, targetFaction);
            EnsurePairCacheDay();
            // targetFaction may be null (it only excludes one enemy from the
            // enemy-strength sum); use the faction itself as a stand-in key so the
            // tuple never carries a null second element.
            return _warStatsCache.GetOrAdd((faction, targetFaction ?? faction), k => ComputeWarStats(k.Item1, targetFaction));
        }

        private WarStats ComputeWarStats(IFaction faction, IFaction targetFaction)
        {
            Clan rulingClan = faction.IsClan ? (faction as Clan) : (faction as Kingdom).RulingClan;
            float valueOfSettlements = faction.Fiefs.Sum((Town f) => (float)(f.IsTown ? 2000 : 1000) + f.Prosperity * 0.33f) * 50f;
            float enemyStrength = 0f;
            foreach (StanceLink stanceLink in BannerKings.Utils.Helpers.GetFactionStances(faction))
            {
                if (stanceLink.IsAtWar && stanceLink.Faction1 != targetFaction && stanceLink.Faction2 != targetFaction && (!stanceLink.Faction2.IsMinorFaction || stanceLink.Faction2.Leader == Hero.MainHero))
                {
                    IFaction faction2 = (stanceLink.Faction1 == faction) ? stanceLink.Faction2 : stanceLink.Faction1;
                    enemyStrength += faction2.CurrentTotalStrength;
                }
            }

            return new WarStats
            {
                RulingClan = rulingClan,
                Strength = faction.CurrentTotalStrength,
                ValueOfSettlements = valueOfSettlements,
                TotalStrengthOfEnemies = enemyStrength
            };
        }

        public struct WarStats
        {
            public Clan RulingClan;
            public float Strength;
            public float ValueOfSettlements;
            public float TotalStrengthOfEnemies;
        }
    }
}



