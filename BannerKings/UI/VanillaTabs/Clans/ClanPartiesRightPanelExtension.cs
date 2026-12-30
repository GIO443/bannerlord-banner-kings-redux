using System.Collections.Generic;
using System.Xml;
using Bannerlord.UIExtenderEx.Attributes;
using Bannerlord.UIExtenderEx.Prefabs2;

namespace BannerKings.UI.VanillaTabs.Clans
{
    /// <summary>
    /// Inserts a "Set Caravan Orders" button into the right-side panel of
    /// Clan → Parties, right beside the existing Change Leader button at the
    /// bottom of the portrait container. The button is bound to mixin
    /// properties on ClanPartyItemVM so it only shows for player-clan
    /// caravans (IsSetCaravanOrdersVisible).
    ///
    /// Bannerlord 1.5+ removed HeroNameParent from ClanPartiesRightPanel.xml
    /// (both SandBox and NavalDLC / War Sails) and moved ChangeLeaderButton
    /// into the portrait Widget. Appending right after the ChangeLeaderButton
    /// wrapper keeps the button in the {CurrentSelectedParty} DataSource and
    /// rendered above the portrait / shadow in both vanilla and War Sails.
    /// </summary>
    [PrefabExtension(
        "ClanPartiesRightPanel",
        "descendant::Widget[Children/ButtonWidget[@Id='ChangeLeaderButton']]")]
    internal class ClanPartiesRightPanelExtension : PrefabExtensionInsertPatch
    {
        private readonly List<XmlNode> _nodes;

        public ClanPartiesRightPanelExtension()
        {
            var doc = new XmlDocument();
            // Match the 60x60 visual size, bottom alignment, and brush of the
            // 1.5.x ChangeLeaderButton, offset horizontally beside it so the
            // two buttons never overlap.
            // IsEnabled="true" is set explicitly because the vanilla
            // ChangeLeaderButton next to us binds to @IsChangeLeaderEnabled
            // (false for caravans — vanilla won't let you change a caravan's
            // leader). Without an explicit IsEnabled, the brush state /
            // gamepad scope can default to disabled-looking visuals.
            doc.LoadXml(@"
<Widget WidthSizePolicy=""Fixed"" HeightSizePolicy=""Fixed"" SuggestedWidth=""60"" SuggestedHeight=""60"" HorizontalAlignment=""Center"" VerticalAlignment=""Bottom"" MarginBottom=""50"" PositionXOffset=""75"" IsVisible=""@IsSetCaravanOrdersVisible"">
  <Children>
    <HintWidget DataSource=""{SetCaravanOrdersHint}"" WidthSizePolicy=""CoverChildren"" HeightSizePolicy=""CoverChildren"" Command.HoverBegin=""ExecuteBeginHint"" Command.HoverEnd=""ExecuteEndHint"" />
    <ButtonWidget Id=""BkSetCaravanOrdersButton"" DoNotPassEventsToChildren=""true"" UpdateChildrenStates=""true"" WidthSizePolicy=""StretchToParent"" HeightSizePolicy=""StretchToParent"" Command.Click=""ExecuteSetCaravanOrders"" Brush=""SPClan.Parties.ChangePartyLeaderIcon"" IsEnabled=""true"" GamepadNavigationIndex=""0"">
      <Children>
        <HintWidget DataSource=""{SetCaravanOrdersHint}"" WidthSizePolicy=""CoverChildren"" HeightSizePolicy=""CoverChildren"" Command.HoverBegin=""ExecuteBeginHint"" Command.HoverEnd=""ExecuteEndHint"" />
      </Children>
    </ButtonWidget>
  </Children>
</Widget>");
            _nodes = new List<XmlNode> { doc };
        }

        public override InsertType Type => InsertType.Append;

        [PrefabExtensionXmlNodes] public IEnumerable<XmlNode> Nodes => _nodes;
    }
}
