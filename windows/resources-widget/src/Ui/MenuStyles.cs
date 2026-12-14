using System.Windows;
using System.Windows.Markup;

namespace ResourcesWidget
{
    // Плоское контекстное меню и подсказки в цветах темы. Пункт с вложенными пунктами раскрывает их справа.
    static class MenuStyles
    {
        const string NS = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

        const string PanelXaml =
@"<Border Background='%BG%' BorderBrush='%BORDER%' BorderThickness='1' CornerRadius='8' Padding='0,4' Margin='0,0,10,10'>
          <Border.Effect><DropShadowEffect BlurRadius='12' ShadowDepth='3' Direction='270' Opacity='0.28'/></Border.Effect>
          <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
        </Border>";

        const string MenuXaml =
@"<Style %NS% TargetType='ContextMenu'>
  <Setter Property='OverridesDefaultStyle' Value='True'/>
  <Setter Property='SnapsToDevicePixels' Value='True'/>
  <Setter Property='HasDropShadow' Value='True'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ContextMenu'>
        %PANEL%
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

        const string ItemXaml =
@"<Style %NS% TargetType='MenuItem'>
  <Setter Property='OverridesDefaultStyle' Value='True'/>
  <Setter Property='Foreground' Value='%TEXT%'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='MenuItem'>
        <Grid>
          <Border x:Name='bd' Background='Transparent' CornerRadius='5' Padding='8,6,16,6' Margin='4,0'>
            <Grid>
              <Grid.ColumnDefinitions>
                <ColumnDefinition Width='*'/>
                <ColumnDefinition Width='Auto'/>
              </Grid.ColumnDefinitions>
              <ContentPresenter ContentSource='Header' RecognizesAccessKey='False'/>
              <TextBlock x:Name='arrow' Grid.Column='1' Text='&#xE76C;' FontFamily='Segoe Fluent Icons, Segoe MDL2 Assets' FontSize='9'
                         Margin='14,1,-6,0' VerticalAlignment='Center' Visibility='Collapsed'/>
            </Grid>
          </Border>
          <Popup x:Name='PART_Popup' Placement='Right' HorizontalOffset='-4' VerticalOffset='-5' AllowsTransparency='True' Focusable='False'
                 PopupAnimation='Fade' IsOpen='{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}'>
            %PANEL%
          </Popup>
        </Grid>
        <ControlTemplate.Triggers>
          <Trigger Property='IsHighlighted' Value='True'>
            <Setter TargetName='bd' Property='Background' Value='%HOVER%'/>
          </Trigger>
          <Trigger Property='Role' Value='SubmenuHeader'>
            <Setter TargetName='arrow' Property='Visibility' Value='Visible'/>
          </Trigger>
          <Trigger Property='IsEnabled' Value='False'>
            <Setter TargetName='bd' Property='Opacity' Value='0.45'/>
          </Trigger>
        </ControlTemplate.Triggers>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

        const string SeparatorXaml =
@"<Style %NS% TargetType='Separator'>
  <Setter Property='OverridesDefaultStyle' Value='True'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='Separator'>
        <Border Height='1' Margin='10,4' Background='%SEP%'/>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

        const string ToolTipXaml =
@"<Style %NS% TargetType='ToolTip'>
  <Setter Property='OverridesDefaultStyle' Value='True'/>
  <Setter Property='HasDropShadow' Value='True'/>
  <Setter Property='Foreground' Value='%TEXT%'/>
  <Setter Property='FontSize' Value='11.5'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ToolTip'>
        <Border Background='%BG%' BorderBrush='%BORDER%' BorderThickness='1' CornerRadius='6' Padding='9,6' SnapsToDevicePixels='True'>
          <ContentPresenter/>
        </Border>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

        const string ScrollBarXaml =
@"<Style %NS% TargetType='ScrollBar'>
  <Setter Property='OverridesDefaultStyle' Value='True'/>
  <Setter Property='SnapsToDevicePixels' Value='True'/>
  <Setter Property='Width' Value='8'/>
  <Setter Property='MinWidth' Value='8'/>
  <Setter Property='Margin' Value='2,2,0,2'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ScrollBar'>
        <Border Background='%SB_TRACK%' CornerRadius='4'>
          <Track x:Name='PART_Track' IsDirectionReversed='True'>
            <Track.DecreaseRepeatButton>
              <RepeatButton Command='ScrollBar.PageUpCommand' Opacity='0' Focusable='False' IsTabStop='False'/>
            </Track.DecreaseRepeatButton>
            <Track.Thumb>
              <Thumb>
                <Thumb.Template>
                  <ControlTemplate TargetType='Thumb'>
                    <Border x:Name='thumbBd' Background='%SB_THUMB%' CornerRadius='3' Margin='1,2'/>
                    <ControlTemplate.Triggers>
                      <Trigger Property='IsMouseOver' Value='True'>
                        <Setter TargetName='thumbBd' Property='Background' Value='%SB_HOVER%'/>
                      </Trigger>
                    </ControlTemplate.Triggers>
                  </ControlTemplate>
                </Thumb.Template>
              </Thumb>
            </Track.Thumb>
            <Track.IncreaseRepeatButton>
              <RepeatButton Command='ScrollBar.PageDownCommand' Opacity='0' Focusable='False' IsTabStop='False'/>
            </Track.IncreaseRepeatButton>
          </Track>
        </Border>
      </ControlTemplate>
    </Setter.Value>
  </Setter>
</Style>";

        public static Style ToolTip(Theme t) { return Parse(ToolTipXaml, t); }
        public static Style Menu(Theme t) { return Parse(MenuXaml, t); }
        public static Style Item(Theme t) { return Parse(ItemXaml, t); }
        public static Style Separator(Theme t) { return Parse(SeparatorXaml, t); }
        public static Style ScrollBar(Theme t) { return Parse(ScrollBarXaml, t); }

        static Style Parse(string xaml, Theme t)
        {
            string s = xaml.Replace("%PANEL%", PanelXaml)
                .Replace("%NS%", NS)
                .Replace("%BG%", Theme.Hex(t.MenuBg.Color))
                .Replace("%BORDER%", Theme.Hex(t.CardBorder.Color))
                .Replace("%TEXT%", Theme.Hex(t.Text.Color))
                .Replace("%HOVER%", Theme.Hex(t.Hover.Color))
                .Replace("%SEP%", Theme.Hex(t.Separator.Color))
                .Replace("%SB_TRACK%", Theme.Hex(Theme.Alpha(t.Track.Color, 0.35)))
                .Replace("%SB_THUMB%", Theme.Hex(Theme.Alpha(t.Muted.Color, 0.55)))
                .Replace("%SB_HOVER%", Theme.Hex(Theme.Alpha(t.Text2.Color, 0.80)));
            return (Style)XamlReader.Parse(s);
        }
    }
}
