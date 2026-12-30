using BannerKings.Behaviours.Caravans;
using Bannerlord.UIExtenderEx.Attributes;
using Bannerlord.UIExtenderEx.ViewModels;
using TaleWorlds.CampaignSystem;
using TaleWorlds.CampaignSystem.Party;
using TaleWorlds.CampaignSystem.ViewModelCollection.ClanManagement;
using TaleWorlds.Core.ViewModelCollection.Information;
using TaleWorlds.Library;
using TaleWorlds.Localization;

namespace BannerKings.UI.VanillaTabs.Clans
{
    /// <summary>
    /// Adds a "Set caravan orders" button next to the Change Leader button on
    /// the right panel of Clan → Parties. Visible only when the selected
    /// party is a player-clan caravan, so it doesn't clutter the panel for
    /// lord parties or non-player caravans.
    ///
    /// Click → opens the same inquiry chain used by the in-conversation
    /// "I want to give you new orders" dialog. CaravanOrdersBehavior is the
    /// single owner of the chain — the mixin is just a UI shortcut.
    /// </summary>
    // handleDerived: Bannerlord 1.5 made ClanPartyItemVM abstract with concrete
    // subclasses (ClanPartyItemWithHeroVM, ClanPartyItemWithPartyVM, and
    // NavalDLC subclasses).
    [ViewModelMixin(true)]
    internal class ClanPartyItemMixin : BaseViewModelMixin<ClanPartyItemVM>
    {
        private readonly ClanPartyItemVM _vm;

        public ClanPartyItemMixin(ClanPartyItemVM vm) : base(vm)
        {
            _vm = vm;
            // v1.9.10.12 — dev-time attach trace removed. It wrote a
            // disk line per party row per clan-screen open and was
            // only useful during the caravan-orders feature rollout.
        }

        private MobileParty SelectedCaravan
        {
            get
            {
                var pb = _vm?.Party;
                if (pb == null) return null;
                var mp = pb.MobileParty;
                if (mp == null || !mp.IsCaravan) return null;
                if (mp.Owner == null || mp.Owner.Clan != Clan.PlayerClan) return null;
                return mp;
            }
        }

        [DataSourceProperty]
        public bool IsSetCaravanOrdersVisible => SelectedCaravan != null;

        // Was: a getter that allocated a fresh HintViewModel + TextObject
        // every redraw, multiplied by every party row in the Clan Parties
        // panel. The hint text is static for the mixin's lifetime — cache.
        private static readonly HintViewModel _setCaravanOrdersHint = new HintViewModel(
            new TextObject("{=bk_clan_caravan_orders_hint}Set this caravan's standing orders (free trade, supply a settlement with food, …)."));

        [DataSourceProperty]
        public HintViewModel SetCaravanOrdersHint => _setCaravanOrdersHint;

        [DataSourceMethod]
        public void ExecuteSetCaravanOrders()
        {
            var caravan = SelectedCaravan;
            if (caravan == null)
            {
                InformationManager.DisplayMessage(new InformationMessage(
                    new TextObject("{=bk_clan_caravan_orders_no_caravan}This party isn't a player-clan caravan.").ToString()));
                return;
            }
            CaravanOrdersBehavior.Instance?.OpenOrdersInquiryFor(caravan);
        }
    }
}
