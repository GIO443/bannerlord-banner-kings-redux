using System.Collections.Generic;
using System.Linq;
using BannerKings.Managers.Education.Lifestyles;
using BannerKings.Managers.Skills;
using Helpers;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Actions;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.Core;
using TaleWorlds.Localization;

namespace BannerKings.Managers.CampaignStart
{
    public class DefaultStartOptions : DefaultTypeInitializer<DefaultStartOptions, StartOption>
    {
        public StartOption Adventurer { get; private set; }

        public StartOption IndebtedLord { get; private set; }

        public StartOption Mercenary { get; private set; }

        public StartOption Outlaw { get; private set; }

        public StartOption Caravaneer { get; private set; }

        public StartOption Gladiator { get; private set; }

        public StartOption Mariner { get; private set; }

        public override IEnumerable<StartOption> All
        {
            get
            {
                yield return Adventurer;
                yield return IndebtedLord;
                yield return Mercenary;
                yield return Outlaw;
                yield return Caravaneer;
                yield return Gladiator;
                yield return Mariner;
            }
        }

        public override void Initialize()
        {
            Adventurer = new StartOption("start_adventurer");
            Adventurer.Initialize(new TextObject("{=0VSP2ghD}Adventurer"),
                new TextObject("{=wTcCEBLB}A free spirit, you are roaming the continent without constraints, or a clear objective. The world is for the taking, will you take your share?"),
                new TextObject("{=2fcEecjz}Vanilla start. No troops, goods or any benefits."),
                1000, 3, 0, 50, 0f,
                null);

            IndebtedLord = new StartOption("start_lord");
            IndebtedLord.Initialize(new TextObject("{=2VoYzCNj}Indebted Lord"),
                new TextObject("{=P1rwCkZJ}After a series of inherited problems and bad decisions, you find yourself in debt. Thankfuly, you are a landed lord, with income from your Lordship. A food supply and a small retinue accompany you, though their loyalty will be tested by the lack of denars..."),
                new TextObject("{=CiWCMaQV}Start as a lord in a kingdom, with a Lordship title. Redcued influence for 5 years. The village you own can be managed by you. Gain Scholarship skill."),
                0, 25, 10, 50, -50f,
                () =>
                {
                    var items = Game.Current.ObjectManager.GetObjectTypeList<ItemObject>();
                    var sumpter = items.FirstOrDefault(x => x.StringId == "sumpter_horse");
                    var culture = Hero.MainHero.Culture;
                    var template = culture?.DefaultPartyTemplate;

                    var roster = MobileParty.MainParty.MemberRoster;
                    if (template?.Stacks != null && template.Stacks.Count > 0)
                    {
                        int highIdx = System.Math.Min(2, template.Stacks.Count - 1);
                        int lowIdx = System.Math.Min(1, template.Stacks.Count - 1);
                        for (var i = 0; i < 10; i++)
                        {
                            var troop = i >= 6 ? template.Stacks[highIdx].Character : template.Stacks[lowIdx].Character;
                            if (troop != null)
                            {
                                roster.AddToCounts(troop, 1);
                            }
                        }
                    }
                    else if (culture?.BasicTroop != null)
                    {
                        roster.AddToCounts(culture.BasicTroop, 10);
                    }

                    if (sumpter != null)
                    {
                        MobileParty.MainParty.ItemRoster.AddToCounts(sumpter, 2);
                    }
                    Hero.MainHero.AddSkillXp(BKSkills.Instance.Scholarship, 2000);

                    // Ensure a landed Indebted Lord starts at least at Clan Tier 1
                    // (scaled automatically by BK's ClanRenown multiplier via ClanTierModel).
                    if (Clan.PlayerClan.Tier < 1)
                    {
                        int tier1Renown = Campaign.Current?.Models?.ClanTierModel?.GetRequiredRenownForTier(1) ?? 50;
                        float renownNeeded = (tier1Renown + 5f) - Clan.PlayerClan.Renown;
                        if (renownNeeded > 0f)
                        {
                            Clan.PlayerClan.AddRenown(renownNeeded, false);
                        }
                    }

                    Kingdom kingdom = ResolveIndebtedLordKingdom();
                    if (kingdom != null)
                    {
                        ChangeKingdomAction.ApplyByJoinToKingdom(Clan.PlayerClan, kingdom, default(CampaignTime), false);
                        BannerKingsConfig.Instance.TitleManager.GiveLordshipOnKingdomJoin(kingdom, Clan.PlayerClan, true);
                    }
                });

            Mercenary = new StartOption("start_mercenary");
            Mercenary.Initialize(new TextObject("{=kLHXZnLY}Mercenary"),
                new TextObject("{=wcWg3KPt}You serve as a free mercenary company, roaming around the continent in search of employment. After a long period of joblessness, you find your company in the verge of collapse, with little morale, food and finances."),
                new TextObject("{=G2yNVZ9R}Start with a mercenary band, in desperate need for plundering gold and food. Party morale reduced for 5 years. Mercenary lifestyle is kickstarted as part of your education."),
                250, 0, 22, 30, 0f,
                () =>
                {
                    var items = Game.Current.ObjectManager.GetObjectTypeList<ItemObject>();
                    var sumpter = items.FirstOrDefault(x => x.StringId == "sumpter_horse");

                    var characters = Game.Current.ObjectManager.GetObjectTypeList<CharacterObject>();
                    var roster = MobileParty.MainParty.MemberRoster;
                    roster.AddToCounts(characters.First(x => x.StringId == "mercenary_1"), 4);
                    roster.AddToCounts(characters.First(x => x.StringId == "mercenary_2"), 6);
                    roster.AddToCounts(characters.First(x => x.StringId == "mercenary_4"), 4);
                    roster.AddToCounts(characters.First(x => x.StringId == "mercenary_3"), 3);
                    roster.AddToCounts(characters.First(x => x.StringId == "mercenary_5"), 5);

                    MobileParty.MainParty.ItemRoster.AddToCounts(sumpter, 8);
                },
                50f,
                null,
                DefaultLifestyles.Instance.Mercenary);

            Outlaw = new StartOption("start_outlaw");
            Outlaw.Initialize(new TextObject("{=GTYYnH9E}Outlaw"),
                new TextObject("{=YLxp50Ln}Lacking in morals, you assemble a party of like-minded brigands, making a living out stealing and plundering. Your efforts, however, have not gone unnoticed by the local authorities."),
                new TextObject("{=rSAjO3Qg}Start with a outlaw band, in desperate need for plundering gold and food. Criminal rating does not reduce for 5 years. Outlaw lifestyle is kickstarted as part of your education."),
                50, 2, 15, 50, 0f,
                () =>
                {
                    var items = Game.Current.ObjectManager.GetObjectTypeList<ItemObject>();
                    var sumpter = items.FirstOrDefault(x => x.StringId == "vlandia_horse");
                    var templates = Game.Current.ObjectManager.GetObjectTypeList<PartyTemplateObject>();
                    var templateName = "looters_template";

                    var culture = Hero.MainHero.Culture;
                    templateName = culture.StringId switch
                    {
                        "sturgia" => "sea_raiders_template",
                        "battania" => "forest_bandits_template",
                        "aserai" => "desert_bandits_template",
                        "khuzait" => "steppe_bandits_template",
                        "vlandia" => "mountain_bandits_template",
                        _ => templateName
                    };

                    var template = templates.First(x => x.StringId == templateName);
                    var roster = MobileParty.MainParty.MemberRoster;

                    for (var i = 0; i < 15; i++)
                    {
                        if (i >= 10 && template.Stacks.Count >= 2)
                        {
                            roster.AddToCounts(template.Stacks[1].Character, 1);
                        }
                        else
                        {
                            roster.AddToCounts(template.Stacks[0].Character, 1);
                        }
                    }

                    MobileParty.MainParty.ItemRoster.Add(new ItemRosterElement(sumpter, 6));
                },
                100f,
                null,
                DefaultLifestyles.Instance.Outlaw);

            Caravaneer = new StartOption("start_caravaneer");
            Caravaneer.Initialize(new TextObject("{=2FW79uHM}Robbed Caravaneer"),
                new TextObject("{=L1QFOwvp}Your caravan has been recently harassed by criminals - most of your belongings are lost, and certainly all your denars. A few goods, mules and wounded soldiers remain."),
                new TextObject("{=dSJsWjyR}Start with a wounded caravan, some food, mules and goods. Party speed is reduced by 5% for 5 years. Caravaneer lifestyle is kickstarted as part of your education."),
                0, 6, 12, 50, 0f,
                () =>
                {
                    var templates = Game.Current.ObjectManager.GetObjectTypeList<PartyTemplateObject>();
                    var template = Hero.MainHero.Culture.CaravanPartyTemplates.GetRandomElement();
                    var party = MobileParty.MainParty;

                    var items = Game.Current.ObjectManager.GetObjectTypeList<ItemObject>();
                    var mule = items.FirstOrDefault(x => x.StringId == "mule");
                    var sumpter = items.FirstOrDefault(x => x.StringId == "sumpter_horse");

                    if (template != null)
                    {
                        var roster = party.MemberRoster;
                        for (var i = 0; i < 12; i++)
                        {
                            var wounded = MBRandom.RandomFloat < 0.6f;
                            if (i >= 7 && template.Stacks.Count >= 2)
                            {
                                roster.AddToCounts(template.Stacks[1].Character, 1, false, wounded ? 1 : 0);
                            }
                            else
                            {
                                roster.AddToCounts(template.Stacks[0].Character, 1, false, wounded ? 1 : 0);
                            }
                        }
                    }

                    party.ItemRoster.AddToCounts(sumpter, 3);
                    party.ItemRoster.AddToCounts(mule, 2);
                    party.ItemRoster.AddToCounts(items.First(x => x.StringId == "leather"), 2);
                    party.ItemRoster.AddToCounts(items.First(x => x.StringId == "pottery"), 3);
                    party.ItemRoster.AddToCounts(items.First(x => x.StringId == "linen"), 2);
                    party.ItemRoster.AddToCounts(items.First(x => x.StringId == "spice"), 1);
                    party.ItemRoster.AddToCounts(items.First(x => x.StringId == "wool"), 4);
                },
                0f,
                null,
                DefaultLifestyles.Instance.Caravaneer);

            Mariner = new StartOption("start_mariner");
            Mariner.Initialize(new TextObject("{=BK_StartMariner}Mariner"),
                new TextObject("{=BK_StartMarinerDesc}You inherited a hull and a small chest of silver from a merchant uncle who never returned from his last voyage. The crew you've gathered are seasoned hands of your homeland's tradition — ready for whatever waters open before you."),
                new TextObject("{=BK_StartMarinerShort}Start with 10,000 gold, a culture-appropriate ship, and ~8 mariner troops. Requires War Sails (NavalDLC) for the ship; without it, you'll keep the gold and crew."),
                10000, 4, 8, 50, 0f,
                () =>
                {
                    var culture = Hero.MainHero.Culture;
                    if (culture == null) return;

                    // Crew: try <culture>_marine_t3 / t4, fall back to basic troop.
                    var characters = TaleWorlds.ObjectSystem.MBObjectManager.Instance
                        .GetObjectTypeList<CharacterObject>();
                    var t3 = characters.FirstOrDefault(c => c?.StringId == culture.StringId + "_marine_t3");
                    var t4 = characters.FirstOrDefault(c => c?.StringId == culture.StringId + "_marine_t4");
                    var fallback = culture.BasicTroop;
                    var roster = MobileParty.MainParty.MemberRoster;
                    if (t3 != null) roster.AddToCounts(t3, 5);
                    else if (fallback != null) roster.AddToCounts(fallback, 5);
                    if (t4 != null) roster.AddToCounts(t4, 3);
                    else if (t3 != null) roster.AddToCounts(t3, 3);
                    else if (fallback != null) roster.AddToCounts(fallback, 3);

                    // Boat: only if War Sails is loaded (CultureObject.AvailableShipHulls
                    // is vanilla but populated by the NavalDLC data load).
                    if (BannerKings.Utils.ModCompat.WarSails)
                    {
                        TryGrantStarterShip(culture);
                    }
                });

            Gladiator = new StartOption("start_gladiator");
            Gladiator.Initialize(new TextObject("{=wTyw0yfR}Gladiator"),
                new TextObject("{=ScHHoM2v}You are an promising athlete, roaming the world looking for a good fight, gold and glory."),
                new TextObject("{=uUjoaben}Start with a couple mercenaries and food. Party size is reduced by 40% for 5 years. Gladiator lifestyle is kickstarted as part of your education."),
                0, 6, 5, 50, 0f,
                () =>
                {
                    var items = Game.Current.ObjectManager.GetObjectTypeList<ItemObject>();

                    var characters = Game.Current.ObjectManager.GetObjectTypeList<CharacterObject>();
                    var roster = MobileParty.MainParty.MemberRoster;
                    roster.AddToCounts(characters.First(x => x.StringId == "mercenary_1"), 4);
                    roster.AddToCounts(characters.First(x => x.StringId == "mercenary_2"), 4);

                    MobileParty.MainParty.ItemRoster.Add(new ItemRosterElement(items.First(x => x.StringId == "oil"), 2));
                },
                0f,
                null,
                DefaultLifestyles.Instance.Gladiator);
        }

        private static Kingdom ResolveIndebtedLordKingdom()
        {
            var activeKingdoms = Kingdom.All.Where(x => x != null && !x.IsEliminated).ToList();
            if (activeKingdoms.Count == 0) return null;

            var culture = Hero.MainHero.Culture;
            if (culture != null)
            {
                var sameCulture = activeKingdoms.Where(x => x.Culture == culture).ToList();
                if (sameCulture.Count > 0)
                {
                    return sameCulture.FirstOrDefault(x => BannerKingsConfig.Instance.TitleManager.GetSovereignTitle(x) != null)
                        ?? sameCulture[0];
                }
            }

            // Fallback for subcultures / culture mods (e.g. BKCE) that do not have
            // an independent kingdom of their own culture: pick the kingdom owning
            // the nearest settlement to the player's starting position.
            if (MobileParty.MainParty != null)
            {
                var pos = MobileParty.MainParty.GetPosition2D;
                Kingdom nearest = null;
                float bestDistSq = float.MaxValue;
                foreach (var settlement in TaleWorlds.CampaignSystem.Settlements.Settlement.All)
                {
                    if (settlement == null || (!settlement.IsTown && !settlement.IsCastle && !settlement.IsVillage)) continue;
                    if (settlement.MapFaction is Kingdom k && !k.IsEliminated)
                    {
                        float d = settlement.GetPosition2D.DistanceSquared(pos);
                        if (d < bestDistSq)
                        {
                            bestDistSq = d;
                            nearest = k;
                        }
                    }
                }
                if (nearest != null) return nearest;
            }

            return activeKingdoms.FirstOrDefault(x => BannerKingsConfig.Instance.TitleManager.GetSovereignTitle(x) != null)
                ?? activeKingdoms[0];
        }

        private static void TryGrantStarterShip(CultureObject culture)
        {
            try
            {
                var hulls = culture?.AvailableShipHulls;
                if (hulls == null || hulls.Count == 0) return;
                // Pick the cheapest hull (proxy: lowest production weight tends
                // to track lowest cost). If no weight info exists, just take
                // the first.
                TaleWorlds.Core.ShipHull pick = null;
                float bestWeight = float.MaxValue;
                foreach (var h in hulls)
                {
                    if (h == null) continue;
                    float w = h.ProductionBuildWeight;
                    if (w < bestWeight) { bestWeight = w; pick = h; }
                }
                if (pick == null) pick = hulls[0];
                if (pick == null) return;

                var ship = new TaleWorlds.CampaignSystem.Naval.Ship(pick);
                TaleWorlds.CampaignSystem.Actions.ChangeShipOwnerAction
                    .ApplyByMobilePartyCreation(MobileParty.MainParty.Party, ship);
            }
            catch
            {
                // War Sails registered but the type surface may differ across
                // patches — fail soft so the rest of the start (gold + crew)
                // still applies.
            }
        }
    }
}