using Helpers;
using BannerKings.Managers.Populations.Estates;
using BannerKings.Models.Vanilla.Abstract;
using BannerKings.Utils;
using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.CharacterDevelopment;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.CampaignSystem.Settlements.Workshops;
using TaleWorlds.Core;
using TaleWorlds.Core.ImageIdentifiers;
using TaleWorlds.Library;
using TaleWorlds.Localization;
using TaleWorlds.SaveSystem;

namespace BannerKings.Behaviours.Mercenary
{
    public class MercenaryCareer
    {
        public MercenaryCareer(Clan clan, Kingdom kingdom, float reputation = 0f)
        {
            Clan = clan;
            Kingdom = kingdom;
            Reputation = reputation;
            KingdomPrivileges = new Dictionary<Kingdom, List<MercenaryPrivilege>>();
            KingdomProgress = new Dictionary<Kingdom, float>();
            LevyTroops = new Dictionary<CultureObject, CustomTroop>();
            ProfessionalTroops = new Dictionary<CultureObject, CustomTroop>();
            PrivilegeTimes = new Dictionary<Kingdom, CampaignTime>();
            if (kingdom != null) AddKingdom(kingdom);
        }

        [SaveableProperty(1)] public Clan Clan { get; private set; }
        [SaveableProperty(2)] public Kingdom Kingdom { get; private set; }
        [SaveableProperty(3)] public float Reputation { get; private set; }

        [SaveableProperty(4)] private Dictionary<Kingdom, List<MercenaryPrivilege>> KingdomPrivileges { get; set; }
        [SaveableProperty(5)] private Dictionary<Kingdom, float> KingdomProgress { get; set; }
        [SaveableProperty(6)] private Dictionary<CultureObject, CustomTroop> LevyTroops { get; set; }
        [SaveableProperty(7)] private Dictionary<CultureObject, CustomTroop> ProfessionalTroops { get; set; }
        [SaveableProperty(8)] private Dictionary<Kingdom, CampaignTime> PrivilegeTimes { get; set; }

        [SaveableProperty(9)] public int ServiceDays { get; private set; }
        [SaveableProperty(10)] public CampaignTime ContractDueDate { get; private set; }
        [SaveableProperty(11)] public CampaignTime LastDismissal { get; private set; }

        public bool HasActiveContractTerm =>
            Kingdom != null && ContractDueDate != CampaignTime.Never && ContractDueDate != CampaignTime.Zero && ContractDueDate.IsFuture;

        public int ContractDaysRemaining =>
            HasActiveContractTerm ? MathF.Ceiling(ContractDueDate.RemainingDaysFromNow) : 0;

        public void ClearActiveContract()
        {
            Kingdom = null;
            ContractDueDate = CampaignTime.Never;
        }

        public void AddPoints()
        {
            KingdomProgress[Kingdom] += 1000f;
            PrivilegeTimes[Kingdom] = CampaignTime.YearsFromNow(-1f);
        }

        public void PostInitialize()
        {
            // Prune-on-load. A saved custom-troop entry can become
            // unreconstructable across modlist changes — most acutely under a
            // total-conversion (e.g. TOR/Warhammer) that swaps the entire
            // culture set, so a saved CultureObject key, its BasicTroop, or the
            // CustomTroop's saved Character no longer resolves and comes back
            // null. CustomTroop.FillCharacter then NREs at OnGameLoaded and
            // crashes the campaign before the map loads
            // (report.butr.link/79E515, 2026-06-08). Rebuild each dictionary
            // keeping only fully-resolvable entries; dropped ones are recreated
            // on demand by AddTroop when that culture next needs a merc troop.
            LevyTroops = PruneAndInitTroops(LevyTroops);
            ProfessionalTroops = PruneAndInitTroops(ProfessionalTroops);

            foreach (var list in KingdomPrivileges.Values)
            {
                foreach (var privilege in list)
                {
                    var copy = DefaultMercenaryPrivileges.Instance.GetById(privilege.StringId);
                    privilege.Initialize(copy.Name, copy.Description, copy.UnAvailableHint, copy.Points,
                        copy.MaxLevel, copy.IsAvailable, copy.OnPrivilegeAdded);
                }
            }
        }

        // Returns a new dictionary containing only the custom-troop entries
        // that fully resolve and reconstruct without throwing. Entries with a
        // null culture key, a culture whose BasicTroop is null, a null troop,
        // or a troop whose saved Character didn't resolve are dropped (and
        // recreated lazily by AddTroop later). Never throws — a single bad
        // entry must not abort the load.
        private static Dictionary<CultureObject, CustomTroop> PruneAndInitTroops(
            Dictionary<CultureObject, CustomTroop> troops)
        {
            var result = new Dictionary<CultureObject, CustomTroop>();
            if (troops == null) return result;

            foreach (var pair in troops)
            {
                var culture = pair.Key;
                var troop = pair.Value;
                if (culture == null || culture.BasicTroop == null
                    || troop == null || troop.Character == null)
                {
                    continue;
                }

                try
                {
                    troop.PostInitialize(culture);
                    result[culture] = troop;
                }
                catch
                {
                    // Drop the entry — unreconstructable across this modlist.
                }
            }

            return result;
        }

        public void Tick(float progress)
        {
            if (Clan.IsUnderMercenaryService && Kingdom != Clan.Kingdom) AddKingdom(Clan.Kingdom);
            if (!Clan.IsUnderMercenaryService || Kingdom == null) return;

            KingdomProgress[Kingdom] += progress;
            ServiceDays++;
            if (((float)ServiceDays / (float)CampaignTime.DaysInYear) % 1f == 0f)
            {
                AddReputation(0.05f, new TextObject("{=YoEwwXZN}A year of service has passed."));
            }

            foreach (MercenaryPrivilege privilege in DefaultMercenaryPrivileges.Instance.All)
            {
                var list = KingdomPrivileges[Kingdom].FindAll(x => x.Equals(privilege));
                if (list.Count > 1)
                {
                    list.RemoveAt(0);
                }
            }

            // Contract layer off (MCM): no due-date renewal prompts; vanilla
            // decides when the clan leaves.
            if (!Settings.BannerKingsSettings.MercenaryContractsEnabled) return;

            if (ContractDueDate != CampaignTime.Never && ContractDueDate != CampaignTime.Zero
                && (ContractDueDate.IsNow || ContractDueDate.IsPast))
            {
                if (Clan == Clan.PlayerClan)
                {
                    if (BannerKingsConfig.Instance.DiplomacyModel.GetScoreOfKingdomToHireMercenary(Kingdom, Clan) >
                        BannerKingsConfig.Instance.DiplomacyModel.GetScoreOfKingdomToSackMercenary(Kingdom, Clan))
                    {
                        InformationManager.ShowInquiry(new InquiryData(new TextObject("{=!}Mercenary Contract").ToString(),
                            new TextObject("{=!}The due date for your service to the {KINGDOM} has come. They are willing to extend your service as their hireling for another year, until {DATE}. Accepting binds your clan to serve another full year. Rejecting concludes the contract here and now - your clan leaves their service immediately, with no penalty, as the agreed term has been served in full.")
                            .SetTextVariable("KINGDOM", Kingdom.Name)
                            .SetTextVariable("DATE", CampaignTime.YearsFromNow(1f).ToString())
                            .ToString(),
                            true,
                            true,
                            GameTexts.FindText("str_accept").ToString(),
                            GameTexts.FindText("str_reject").ToString(),
                            () => ExtendTime(),
                            () => EndContract(),
                            Utils.Helpers.GetKingdomDecisionSound()),
                            true,
                            true);
                    }
                    else
                    {
                        EndContract(true);
                    }
                }
                else if (Kingdom.RulingClan == Clan.PlayerClan)
                {
                    InformationManager.ShowInquiry(new InquiryData(new TextObject("{=!}Mercenary Contract").ToString(),
                            new TextObject("{=!}The due date for {CLAN}'s service to your realm has come. It is your choice to extend the binding of the contract for another year, until {DATE}. Doing so will make it unlikely for them to preemptively leave their service, though releasing them before the new due date will negatively impact their predisposition towards you. Rejecting concludes the contract here and now with no penalty, as the agreed term has been served in full.")
                            .SetTextVariable("CLAN", Clan.Name)
                            .SetTextVariable("DATE", CampaignTime.YearsFromNow(1f).ToString())
                            .ToString(),
                            true,
                            true,
                            GameTexts.FindText("str_accept").ToString(),
                            GameTexts.FindText("str_reject").ToString(),
                            () => ExtendTime(),
                            () => EndContract(),
                            Utils.Helpers.GetKingdomDecisionSound()),
                            true,
                            true);
                }
            }
        }

        public bool HasPrivilegeCurrentKingdom(MercenaryPrivilege privilege)
        {
            if (Kingdom == null) return false;
            EnsureKingdomInitialized(Kingdom);
            return KingdomPrivileges[Kingdom].Any(x => x.Equals(privilege));
        }

        public void AddReputation(float reputation, TextObject reason)
        {
            Reputation += reputation;
            Reputation = MathF.Clamp(Reputation, 0f, 1f);

            if (Clan == Clan.PlayerClan)
            {
                if (reputation > 0f)
                    MBInformationManager.AddQuickInformation(new TextObject("{=H7GxnhBB}You have gained {REPUTATION}% mercenary reputation! {REASON}")
                        .SetTextVariable("REPUTATION", reputation * 100f)
                        .SetTextVariable("REASON", reason));
                else
                    MBInformationManager.AddQuickInformation(new TextObject("{=!}You have lost {REPUTATION}% mercenary reputation! {REASON}")
                        .SetTextVariable("REPUTATION", MathF.Abs(reputation * 100f))
                        .SetTextVariable("REASON", reason));
            }
        }

        public bool HasTimePassedForPrivilege(Kingdom kingdom)
        {
            if (kingdom == null) return false;
            EnsureKingdomInitialized(kingdom);
            return PrivilegeTimes[kingdom].ElapsedSeasonsUntilNow >= 2f;
        }

        public CampaignTime GetPrivilegeTime(Kingdom kingdom)
        {
            if (kingdom == null) return CampaignTime.Zero;
            EnsureKingdomInitialized(kingdom);
            return PrivilegeTimes[kingdom];
        }

        public int GetPrivilegeLevelCurrentKingdom(MercenaryPrivilege privilege)
        {
            if (Kingdom == null) return 0;
            EnsureKingdomInitialized(Kingdom);
            int result = 0;
            var current = KingdomPrivileges[Kingdom].FirstOrDefault(x => x.Equals(privilege));
            if (current != null)
            {
                result = current.Level;
            }

            return result;
        }

        internal bool IsTroopCustom(CharacterObject character)
        {
            var culture = character.Culture;
            bool matches = false;
            if (LevyTroops.ContainsKey(culture))
            {
                matches = LevyTroops[culture].Character == character;
            }

            if (!matches && ProfessionalTroops.ContainsKey(culture))
            {
                matches = ProfessionalTroops[culture].Character == character;
            }

            return matches;
        }

        internal bool CanLevelUpPrivilege(MercenaryPrivilege privilege)
        {
            if (Kingdom == null) return false;
            EnsureKingdomInitialized(Kingdom);
            if (KingdomPrivileges[Kingdom].Contains(privilege))
            {
                var currentPrivilege = KingdomPrivileges[Kingdom].First(x => x.Equals(privilege));
                return currentPrivilege.Level < currentPrivilege.MaxLevel &&
                    KingdomProgress[Kingdom] > currentPrivilege.Points &&
                    currentPrivilege.IsAvailable(this) && HasTimePassedForPrivilege(Kingdom);
            }
            // Un-owned privilege: also gate on IsAvailable so contractor-state
            // restrictions (Workshop / Estate / Barony grants the kingdom can't
            // currently fulfil) show as disabled in the picker rather than
            // silently failing inside AddPrivilege.OnPrivilegeAdded.
            return KingdomProgress[Kingdom] > privilege.Points &&
                   privilege.IsAvailable(this) &&
                   HasTimePassedForPrivilege(Kingdom);
        }

        public void AddKingdom(Kingdom kingdom)
        {
            Kingdom = kingdom;
            if (!KingdomPrivileges.ContainsKey(kingdom))
            {
                KingdomPrivileges.Add(kingdom, new List<MercenaryPrivilege>());
            }

            if (!KingdomProgress.ContainsKey(kingdom))
            {
                KingdomProgress.Add(kingdom, 0f);
            }

            if (!PrivilegeTimes.ContainsKey(kingdom))
            {
                PrivilegeTimes.Add(kingdom, CampaignTime.Now);
            }

            ContractDueDate = CampaignTime.YearsFromNow(1f);
        }

        // Read-side lazy init. Older saves — and any path that mutates Kingdom
        // without going through AddKingdom — can leave the per-kingdom dicts
        // unpopulated. A bare KingdomPrivileges[kingdom] / PrivilegeTimes[kingdom]
        // then throws KeyNotFoundException; in the VM that aborts the refresh
        // and the Ask-for-Privilege button stays at its default (greyed) state.
        // Seeding PrivilegeTimes to CampaignTime.Zero rather than .Now means a
        // legacy mercenary clan isn't artificially locked out for two seasons
        // on load — they're treated as having already served the cooldown,
        // which matches what the player actually experienced.
        private void EnsureKingdomInitialized(Kingdom kingdom)
        {
            if (kingdom == null) return;
            if (!KingdomPrivileges.ContainsKey(kingdom))
                KingdomPrivileges.Add(kingdom, new List<MercenaryPrivilege>());
            if (!KingdomProgress.ContainsKey(kingdom))
                KingdomProgress.Add(kingdom, 0f);
            if (!PrivilegeTimes.ContainsKey(kingdom))
                PrivilegeTimes.Add(kingdom, CampaignTime.Zero);
        }

        public void CheckFiring(Kingdom kingdom)
        {
            if (kingdom == null) return;
            DiplomacyModel model = BannerKingsConfig.Instance.DiplomacyModel;
            int remainingDays = ContractDaysRemaining;
            bool earlyFiring = remainingDays > 0;

            if (!earlyFiring)
            {
                FireMercenary(kingdom);
                return;
            }

            if (Clan != Clan.PlayerClan)
            {
                if (model.WillMercenaryDeclareWar(kingdom, Clan).ResultNumber > 0f)
                {
                    foreach (Kingdom enemy in FactionHelper.GetEnemyKingdoms(kingdom))
                    {
                        if (model.GetScoreOfKingdomToHireMercenary(enemy, Clan) > 0f &&
                            model.GetScoreOfMercenaryToJoinKingdom(Clan, enemy) > 0f)
                        {
                            LeaveForEnemy(kingdom, enemy);
                            if (kingdom == Hero.MainHero.MapFaction)
                                InformationManager.DisplayMessage(new InformationMessage(
                                    new TextObject("{=!}The {CLAN} has joined the {KINGDOM} in retaliation to being fired!")
                                    .SetTextVariable("CLAN", Clan.Name)
                                    .SetTextVariable("KINGDOM", enemy.Name)
                                    .ToString(),
                                    Color.FromUint(Utils.TextHelper.COLOR_LIGHT_RED)));
                            return;
                        }
                    }
                }
      
                if (model.GetScoreOfMercenaryToJoinKingdom(Clan, kingdom) > model.GetScoreOfMercenaryToLeaveKingdom(Clan, kingdom))
                    RefuseDismissal(kingdom);
                else FireMercenary(kingdom);
            }
            else ShowPlayerLeaveOptions(kingdom, remainingDays);
        }

        private void ShowPlayerLeaveOptions(Kingdom kingdom, int remainingDays)
        {
            DiplomacyModel model = BannerKingsConfig.Instance.DiplomacyModel;
            int finalReward = GetFiringGoldReward(kingdom);
            InformationManager.ShowInquiry(new InquiryData(new TextObject("{=!}Mercenary Dismissal").ToString(),
                new TextObject("{=!}{RULER} has decided the {KINGDOM} shall no longer need the services of your company. As per contract, {DAYS} days of service remain, for which they are willing to pay {GOLD}{GOLD_ICON} as compensation.{newline}{newline}You can concede to their decision, or resist it. Resisting it may be done by continued service, or disbanding the {KINGDOM} and joining their enemies.")
                .SetTextVariable("KINGDOM", kingdom.Name)
                .SetTextVariable("RULER", kingdom.Leader.Name)
                .SetTextVariable("DAYS", remainingDays)
                .SetTextVariable("GOLD", finalReward)
                .ToString(),
                true,
                true,
                GameTexts.FindText("str_accept").ToString(),
                new TextObject("{=!}Resist").ToString(),
                () =>
                {
                    FireMercenary(kingdom);
                },
                () =>
                {
                    int influence = MBRandom.RoundRandomized(MathF.Min(Clan.Influence,
                        BannerKingsConfig.Instance.InfluenceModel.CalculateInfluenceCap(Clan).ResultNumber * 0.15f));

                    var enemies = FactionHelper.GetEnemyKingdoms(kingdom);
                    InformationManager.ShowInquiry(new InquiryData(new TextObject("{=!}Resisting Dismissal").ToString(),
                        new TextObject("{=!}You may resist the dismissal by relenting to give on your contract, or by joining the enemies of the {KINGDOM} - if they have any. By denying your dismissal, you will lose {INFLUENCE}{INFLUENCE_ICON} and opinion with {RULER}.{newline}{newline}By joining their enemies, you shall be branded a criminal, hated by the ruler and your whole company be less regarded by all the royal households of {KINGDOM}.")
                        .SetTextVariable("KINGDOM", kingdom.Name)
                        .SetTextVariable("RULER", kingdom.Leader.Name)
                        .SetTextVariable("INFLUENCE", influence)
                        .SetTextVariable("INFLUENCE_ICON", TextHelper.INFLUENCE_ICON)
                        .ToString(),
                        true,
                        !enemies.IsEmpty(),
                        new TextObject("{=!}Reject Dismissal").ToString(),
                        new TextObject("{=!}Join Enemies").ToString(),
                        () =>
                        {
                            RefuseDismissal(kingdom);
                        },
                        () =>
                        {
                            List<InquiryElement> options = new List<InquiryElement>();
                            foreach (Kingdom enemy in enemies)
                            {
                                bool enabled = model.GetScoreOfKingdomToHireMercenary(enemy, Clan) > 0f;
                                TextObject hint = enabled ?
                                    new TextObject("{=!}The {KINGDOM} is willing to accept you. They have a strength of {STRENGTH} relative to your current employers.")
                                    .SetTextVariable("KINGDOM", enemy.Name)
                                    .SetTextVariable("STRENGTH", ((enemy.CurrentTotalStrength / kingdom.CurrentTotalStrength) * 100f).ToString("0"))
                                    :
                                    new TextObject("{=!}The {KINGDOM} is not willing to accept you.")
                                    .SetTextVariable("KINGDOM", enemy.Name);
                                options.Add(new InquiryElement(enemy,
                                    enemy.Name.ToString(),
                                    new BannerImageIdentifier(enemy.Banner),
                                    enabled,
                                    hint.ToString()
                                    ));
                            }

                            MBInformationManager.ShowMultiSelectionInquiry(new MultiSelectionInquiryData(
                                new TextObject("{=!}Join Enemies").ToString(),
                                new TextObject("{=!}By accusing the break of contract by {RULER}, you choose to join their enemies. Doing so will have you declared a criminal within the {KINGDOM}, and cause deep resent within their noble peers, specially so with {RULER}")
                                .SetTextVariable("KINGDOM", kingdom.Name)
                                .SetTextVariable("RULER", kingdom.Leader.Name)
                                .ToString(),
                                options,
                                true,
                                1,
                                1,
                                GameTexts.FindText("str_accept").ToString(),
                                "",
                                (List<InquiryElement> list) =>
                                {
                                    if (list == null || list.Count == 0) return;
                                    Kingdom enemy = (Kingdom)list.First().Identifier;
                                    LeaveForEnemy(kingdom, enemy);
                                },
                                (List<InquiryElement> list) =>
                                {
                                    ShowPlayerLeaveOptions(kingdom, remainingDays);
                                }));
                        }));
                },
                Utils.Helpers.GetKingdomDecisionSound()),
                true,
                true);
        }

        private void RefuseDismissal(Kingdom kingdom)
        {
            LastDismissal = CampaignTime.Now;
            ChangeRelationAction.ApplyRelationChangeBetweenHeroes(Clan.Leader, kingdom.Leader, -15);
        }

        private void LeaveForEnemy(Kingdom original, Kingdom enemy)
        {
            FireMercenary(original);
            if (Clan == Clan.PlayerClan)
                ChangeCrimeRatingAction.Apply(original, 100f - original.MainHeroCrimeRating, true);
            ChangeRelationAction.ApplyRelationChangeBetweenHeroes(Clan.Leader, original.Leader, -60);
            foreach (Clan clan in original.Clans)
                foreach (Hero hero in Clan.Heroes)
                    ChangeRelationAction.ApplyRelationChangeBetweenHeroes(clan.Leader, hero, -10, false);
  
            ChangeKingdomAction.ApplyByJoinFactionAsMercenary(Clan, enemy);
        }

        public void FireMercenary(Kingdom kingdom)
        {
            if (Clan.Kingdom == kingdom)
            {
                RemoveKingdom(kingdom, true);
                ChangeKingdomAction.ApplyByLeaveKingdomAsMercenary(Clan);
            }
        }

        public int GetFiringGoldReward(Kingdom kingdom)
        {
            if (!HasActiveContractTerm || kingdom?.RulingClan?.Leader == null) return 0;
            float generosity = kingdom.RulingClan.Leader.GetTraitLevel(DefaultTraits.Generosity);
            float cashBack = 0.5f + (generosity * 0.25f);
            float reward = Clan.Influence * (1f / Campaign.Current.Models.ClanFinanceModel.RevenueSmoothenFraction()) * Clan.MercenaryAwardMultiplier;
            return MathF.Max(0, MathF.Ceiling(reward * ContractDueDate.RemainingDaysFromNow * cashBack));
        }

        public float GetFiringRelationImpact()
        {
            int daysLeft = ContractDaysRemaining;
            return daysLeft > 0 ? -MBMath.Map(MathF.Min(daysLeft, CampaignTime.DaysInYear), 1, CampaignTime.DaysInYear, 15, 50) : 0;
        }

        public void RemoveKingdom(Kingdom kingdom, bool fired = false)
        {
            if (Kingdom != kingdom) return;

            int daysLeft = ContractDaysRemaining;
            Hero ruler = kingdom?.RulingClan?.Leader;
            if (Settings.BannerKingsSettings.MercenaryContractsEnabled
                && daysLeft > 0 && daysLeft <= CampaignTime.DaysInYear
                && ruler != null && Clan.Leader != null)
            {
                float relation = -MBMath.Map(daysLeft, 1, CampaignTime.DaysInYear, 15, 50);
                if (!fired)
                {
                    ChangeRelationAction.ApplyRelationChangeBetweenHeroes(Clan.Leader, ruler, (int)relation);
                    AddReputation(relation * 0.005f, new TextObject("{=!}Left service with {DAYS} days remaining.")
                        .SetTextVariable("DAYS", (int)daysLeft));

                    foreach (Hero member in Clan.AliveLords)
                    {
                        if (member == Clan.Leader) continue;
                        ChangeRelationAction.ApplyRelationChangeBetweenHeroes(member, ruler, (int)(relation / 2f));
                    }
                }
                else
                {
                    int finalReward = GetFiringGoldReward(kingdom);
                    GiveGoldAction.ApplyBetweenCharacters(kingdom.RulingClan.Leader, Clan.Leader, finalReward, true);

                    if (Clan != Clan.PlayerClan)
                    {
                        ChangeRelationAction.ApplyRelationChangeBetweenHeroes(ruler, Clan.Leader, (int)relation);
                        foreach (Hero member in Clan.AliveLords)
                        {
                            if (member == Clan.Leader) continue;
                            ChangeRelationAction.ApplyRelationChangeBetweenHeroes(ruler, member, (int)(relation / 2f));
                        }
                    }
                    else
                    {
                        InformationManager.DisplayMessage(new InformationMessage(
                            new TextObject("{=!}The lords of {KINGDOM} have decided to release you from your service with {DAYS} left in the contract. Due to their generosity, {RULER} has sent you {GOLD}{GOLD_ICON} for your remaining {INFLUENCE}{INFLUENCE_ICON}.")
                            .SetTextVariable("KINGDOM", kingdom.Name)
                            .SetTextVariable("DAYS", (int)daysLeft)
                            .SetTextVariable("RULER", kingdom.RulingClan.Leader.Name)
                            .SetTextVariable("GOLD", finalReward)
                            .SetTextVariable("INFLUENCE", (int)Clan.Influence)
                            .SetTextVariable("INFLUENCE_ICON", Utils.TextHelper.INFLUENCE_ICON)
                            .ToString(),
                            Color.FromUint(Utils.TextHelper.COLOR_LIGHT_YELLOW)));
                    }
                }
            }

            Kingdom = null;
            ContractDueDate = CampaignTime.Never;
        }

        public void ExtendTime() => ContractDueDate = CampaignTime.YearsFromNow(1f);

        // Decline to renew an expired contract (or kingdom declined to renew):
        // leave the kingdom now. Only reached once the due date has elapsed -
        // ApplyByLeaveKingdomAsMercenary fires OnClanChangedKingdom ->
        // RemoveKingdom, whose daysLeft <= 0 branch waives the relation /
        // reputation penalty. No lord visit, no penalty.
        public void EndContract(bool declinedByKingdom = false)
        {
            var kingdom = Kingdom;
            if (kingdom == null || !Clan.IsUnderMercenaryService) return;
            bool playerWasRuler = kingdom.RulingClan == Clan.PlayerClan;
            ChangeKingdomAction.ApplyByLeaveKingdomAsMercenary(Clan);
            if (Clan == Clan.PlayerClan)
            {
                if (declinedByKingdom)
                {
                    InformationManager.ShowInquiry(new InquiryData(
                        new TextObject("{=!}Mercenary Contract Concluded").ToString(),
                        new TextObject("{=BKmercContractDeclined}The due date for your mercenary service to the {KINGDOM} has come, and they have elected not to renew your contract. Your clan has left their service with no penalty, as the agreed term was served in full.")
                        .SetTextVariable("KINGDOM", kingdom.Name)
                        .ToString(),
                        true,
                        false,
                        GameTexts.FindText("str_ok").ToString(),
                        string.Empty,
                        null,
                        null,
                        Utils.Helpers.GetKingdomDecisionSound()),
                        true,
                        true);
                }
                else
                {
                    InformationManager.DisplayMessage(new InformationMessage(
                        new TextObject("{=BKmercContractEnd}Your mercenary contract with the {KINGDOM} has concluded. The agreed term was served in full, so there is no penalty.")
                        .SetTextVariable("KINGDOM", kingdom.Name)
                        .ToString(),
                        Color.FromUint(Utils.TextHelper.COLOR_LIGHT_BLUE)));
                }
            }
            else if (playerWasRuler)
            {
                InformationManager.DisplayMessage(new InformationMessage(
                    new TextObject("{=BKmercContractEndRuler}The mercenary contract of {CLAN} with the {KINGDOM} has concluded. The agreed term was served in full, so there is no penalty.")
                    .SetTextVariable("CLAN", Clan.Name)
                    .SetTextVariable("KINGDOM", kingdom.Name)
                    .ToString(),
                    Color.FromUint(Utils.TextHelper.COLOR_LIGHT_BLUE)));
            }
        }

        public float GetPoints(Kingdom kingdom)
        {
            if (kingdom == null) return 0f;

            if (KingdomProgress.ContainsKey(kingdom))
            {
                return KingdomProgress[kingdom];
            }

            return 0f;
        }

        internal List<MercenaryPrivilege> GetPrivileges(Kingdom kingdom)
        {
            var list = new List<MercenaryPrivilege>();
            if (kingdom == null) return list;
            EnsureKingdomInitialized(kingdom);

            foreach (var kingdomPrivilege in KingdomPrivileges[kingdom])
            {
                list.Add(kingdomPrivilege);
            }

            return list;
        }

        internal void AddPrivilege(MercenaryPrivilege privilege)
        {
            if (Kingdom == null) return;
            EnsureKingdomInitialized(Kingdom);

            MercenaryPrivilege newPrivilege;
            if (KingdomPrivileges[Kingdom].Contains(privilege))
            {
                newPrivilege = KingdomPrivileges[Kingdom].First(x => x.Equals(privilege));
            }
            else
            {
                newPrivilege = new MercenaryPrivilege(privilege.StringId);
                newPrivilege.Initialize(privilege.Name, privilege.Description,
                    privilege.UnAvailableHint, privilege.Points,
                    privilege.MaxLevel,
                    privilege.IsAvailable,
                    privilege.OnPrivilegeAdded);
            }

            bool granted = privilege.OnPrivilegeAdded(this);
            if (granted)
            {
                KingdomProgress[Kingdom] -= privilege.Points;
                if (KingdomPrivileges[Kingdom].Contains(privilege))
                {
                    KingdomPrivileges[Kingdom].First(x => x.Equals(privilege)).IncreaseLevel();
                }
                else
                {
                    KingdomPrivileges[Kingdom].Add(newPrivilege);
                    newPrivilege.IncreaseLevel();
                }

                PrivilegeTimes[Kingdom] = CampaignTime.Now;
                if (Clan == Clan.PlayerClan)
                {
                    MBInformationManager.AddQuickInformation(new TextObject("{=pqydS2kr}{CLAN} has acquired the {PRIVILEGE} privilege!")
                        .SetTextVariable("CLAN", Clan.PlayerClan.Name)
                        .SetTextVariable("PRIVILEGE", privilege.Name),
                        0,
                        null,
                        null, Utils.Helpers.GetKingdomDecisionSound());
                }
            }
            else if (Clan == Clan.PlayerClan)
            {
                // Fallback feedback. The Workshop/Estate behaviors print their
                // own specific failure reasons inside OnPrivilegeAdded; Barony
                // and FullPeerage do not. Without this, the player clicks
                // Accept on the inquiry, the privilege silently fails, and
                // there is no signal anything happened — indistinguishable
                // from "the button is broken".
                InformationManager.DisplayMessage(new InformationMessage(
                    new TextObject("{=Bk5oPrivFail}Your contractor was not able to grant the {PRIVILEGE} privilege at this time.")
                        .SetTextVariable("PRIVILEGE", privilege.Name)
                        .ToString()));
            }
        }

        internal CustomTroop GetTroop(Kingdom kingdom, bool isLevy = true)
        {
            var culture = kingdom.Culture;
            if (isLevy)
            {
                if (LevyTroops.ContainsKey(culture))
                {
                    return LevyTroops[culture];
                }
            }
            else
            {
                if (ProfessionalTroops.ContainsKey(culture))
                {
                    return ProfessionalTroops[culture];
                }
            }

            return null;
        }

        internal CustomTroop GetTroop(CultureObject culture, bool isLevy = true)
        {
            if (isLevy)
            {
                if (LevyTroops.ContainsKey(culture))
                {
                    return LevyTroops[culture];
                }
            }
            else
            {
                if (ProfessionalTroops.ContainsKey(culture))
                {
                    return ProfessionalTroops[culture];
                }
            }

            return null;
        }

        internal void AddTroop(Kingdom kingdom, CharacterObject troop, bool isLevy = true)
        {
            var culture = kingdom.Culture;
            if (isLevy)
            {
                if (LevyTroops.ContainsKey(culture))
                {
                    LevyTroops[culture].Character = troop;
                }
                else
                {
                    LevyTroops.Add(culture, new CustomTroop(troop));
                }
            }
            else
            {
                if (ProfessionalTroops.ContainsKey(culture))
                {
                    ProfessionalTroops[culture].Character = troop;
                }
                else
                {
                    ProfessionalTroops.Add(culture, new CustomTroop(troop));
                }
            }
        }

        internal static Workshop GetWorkshopPrivilege(MercenaryCareer career)
        {
            Workshop workshop = null;
            var clan = career.Kingdom.RulingClan;
            foreach (var town in clan.Fiefs)
            {
                foreach (var wk in town.Workshops)
                {
                    if (wk.Owner.IsNotable || wk.Owner.Clan == clan)
                    {
                        float workshopCost = BannerKingsConfig.Instance.WorkshopModel.GetCostForPlayer(wk);
                        if (clan.Gold >= workshopCost && workshopCost < 300000f)
                        {
                            workshop = wk;
                            break;
                        }
                    }
                }
            }

            return workshop;
        }

        internal static Estate GetEstatePrivilege(MercenaryCareer career)
        {
            Estate estate = null;
            var clan = career.Kingdom.RulingClan;
            foreach (var village in clan.Villages)
            {
                var data = BannerKingsConfig.Instance.PopulationManager.GetPopData(village.Settlement);
                if (data != null && data.EstateData != null)
                {
                    foreach (var et in data.EstateData.Estates)
                    {
                        var action = BannerKingsConfig.Instance.EstatesModel.GetGrant(et, clan.Leader, career.Clan.Leader);
                        if (action.Possible)
                        {
                            estate = et;
                        }
                    }
                }
            }

            return estate;
        }

        internal static Settlement GetBaronyPrivilege(MercenaryCareer career)
        {
            Settlement castle = null;
            var clan = career.Kingdom.RulingClan;
            if (clan.Fiefs.Count > 1)
            {
                var capital = TaleWorlds.CampaignSystem.Campaign.Current.GetCampaignBehavior<BKCapitalBehavior>().GetCapital(clan.Kingdom);
                foreach (var fief in clan.Fiefs)
                {
                    var title = BannerKingsConfig.Instance.TitleManager.GetTitle(fief.Settlement);
                    if (fief.IsCastle && title != null && title.deJure == clan.Leader && fief != capital)
                    {
                        var action = BannerKingsConfig.Instance.TitleModel.GetAction(Managers.Titles.ActionType.Grant, title,
                            title.deJure, career.Clan.Leader);
                        if (action.Possible)
                        {
                            castle = fief.Settlement;
                            break;
                        }
                    }
                }
            }

            return castle;
        }
    }
}
