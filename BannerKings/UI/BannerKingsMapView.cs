using System;
using BannerKings.Managers.Populations;
using BannerKings.UI.CampaignStart;
using BannerKings.UI.Cultures;
using BannerKings.UI.Estates;
using BannerKings.UI.Management.BannerKings.UI.Panels;
using BannerKings.UI.Management.Villages;
using BannerKings.UI.Marriages;
using BannerKings.UI.Titles;
using SandBox.View.Map;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Settlements;
using TaleWorlds.Engine.GauntletUI;
using TaleWorlds.ScreenSystem;
using TaleWorlds.TwoDimension;
using ReligionVM = BannerKings.UI.VanillaTabs.Character.Religion.ReligionVM;

namespace BannerKings.UI
{
    public class BannerKingsMapView : MapView
    {
        public string id;
        private GauntletLayer Layer { get; set; }
        private ScreenBase _attachedScreen;
        private BannerKingsViewModel VM { get; set; }
        private SpriteCategory categoryDeveloper, categoryEncyclopedia, categoryTownManagement;

        public BannerKingsMapView(string id)
        {
            this.id = id;
            CreateLayout();
        }

        protected override void CreateLayout()
        {
            base.CreateLayout();
            var spriteData = UIResourceManager.SpriteData;
            var resourceContext = UIResourceManager.ResourceContext;
            var resourceDepot = UIResourceManager.ResourceDepot;

            categoryDeveloper = spriteData.SpriteCategories["ui_characterdeveloper"];
            categoryDeveloper.Load(resourceContext, resourceDepot);

            categoryEncyclopedia = spriteData.SpriteCategories["ui_encyclopedia"];
            categoryEncyclopedia.Load(resourceContext, resourceDepot);

            // The village project popup (VillageProjectWindow) reuses vanilla
            // building-icon sprite codes (e.g. "building_fortifications") the
            // same way the base-game Town Management screen does. Those icons
            // live in the "ui_town_management" sprite category, which vanilla
            // loads automatically for its own screen but which this custom
            // popup never requested — so every building/project icon rendered
            // as a blank circle even when VisualCode was set correctly. Load
            // it here, same pattern as the two categories above.
            categoryTownManagement = spriteData.SpriteCategories["ui_town_management"];
            categoryTownManagement.Load(resourceContext, resourceDepot);
            //UIManager.Instance.BKScreen.OnFinalize();
            var tuple = GetVM(id);
            if (tuple.Item1 != null)
            {
                // Attach to ScreenManager.TopScreen (falling back to MapScreen.Instance)
                // rather than hardcoding MapScreen.Instance. When a conversation is opened
                // via Diplomacy's "Send Messenger" (or inside a keep/town 3D scene), the
                // active screen is a MissionScreen pushed above MapScreen — adding the
                // popup layer to MapScreen left MarriageProposalWindow hidden behind it.
                ScreenBase targetScreen = ScreenManager.TopScreen ?? MapScreen.Instance;
                if (targetScreen == null) return;

                int localOrder = 500;
                if (targetScreen.Layers != null)
                {
                    foreach (var existingLayer in targetScreen.Layers)
                    {
                        if (existingLayer?.InputRestrictions == null) continue;
                        int order = existingLayer.InputRestrictions.Order;
                        if (order < 10000 && order >= localOrder)
                        {
                            localOrder = order + 10;
                        }
                    }
                }

                Layer = new GauntletLayer("BannerKingsMapView", localOrder);
                VM = tuple.Item1;
                Layer.LoadMovie(tuple.Item2, tuple.Item1);
                Layer.InputRestrictions.SetInputRestrictions(true);
                targetScreen.AddLayer(Layer);
                _attachedScreen = targetScreen;
                ScreenManager.TrySetFocus(Layer);
            }
        }

        private (BannerKingsViewModel, string) GetVM(string id)
        {
            PopulationData data = null;
            if (Settlement.CurrentSettlement != null)
            {
                data = BannerKingsConfig.Instance.PopulationManager.GetPopData(Settlement.CurrentSettlement);
            }

            switch (id)
            {
                case "population":
                    return (new PopulationVM(data), "PopulationWindow");
                case "estates":
                    return (new EstatesVM(data), "EstatesWindow");
                case "vilage_project":
                    return (new VillageProjectVM(data), "VillageProjectWindow");
                case "titles":
                {
                    var title = BannerKingsConfig.Instance.TitleManager.GetTitle(Settlement.CurrentSettlement);
                    var duchy = BannerKingsConfig.Instance.TitleManager.GetDuchy(title);
                    var sovereign = title?.Sovereign;

                    if (title == null)
                    {
                        title = BannerKingsConfig.Instance.TitleManager.GetSovereignTitle(Clan.PlayerClan.Kingdom);
                    }

                    if (sovereign != null)
                    {
                        return (new DemesneHierarchyVM(sovereign), "TitlesWindow");
                    }
                    else if (duchy != null)
                    {
                        return (new DemesneHierarchyVM(duchy), "TitlesWindow");
                    }
                    else if (title != null)
                    {
                        return (new DemesneHierarchyVM(title), "TitlesWindow");
                    }

                    return (null, "TitlesWindow");
                }
                case "cultures":
                    return (new CultureTabVM(), "CultureTabWindow");
                case "religions":
                    if (!BannerKings.Settings.BannerKingsSettings.Instance.EnableReligion) return (null, "ReligionPopup");
                    return (new ReligionVM(data), "ReligionPopup");
                case "campaignStart":
                    return new ValueTuple<BannerKingsViewModel, string>(new CampaignStartVM(), "CampaignStartPopup");
                case "religionStart":
                    if (!BannerKings.Settings.BannerKingsSettings.Instance.EnableReligion)
                        return new ValueTuple<BannerKingsViewModel, string>(null, "ReligionStartPopup");
                    return new ValueTuple<BannerKingsViewModel, string>(new ReligionStartVM(), "ReligionStartPopup");
                case "marriage":
                    if (Hero.OneToOneConversationHero?.Clan == null)
                        return new ValueTuple<BannerKingsViewModel, string>(null, "MarriageProposalWindow");
                    return new ValueTuple<BannerKingsViewModel, string>(new MarriageContractProposalVM(Hero.OneToOneConversationHero),
                        "MarriageProposalWindow");
                default:
                    return (new PopulationVM(data), "PopulationWindow");
            }
        }

        public void Close()
        {
            if (Layer != null)
            {
                Layer.InputRestrictions.ResetInputRestrictions();
                ScreenManager.TryLoseFocus(Layer);
                (_attachedScreen ?? MapScreen.Instance)?.RemoveLayer(Layer);
                Layer = null;
                _attachedScreen = null;
            }
        }

        public void Refresh()
        {
            if (VM != null)
            {
                VM.RefreshValues();
            }
        }
    }
}