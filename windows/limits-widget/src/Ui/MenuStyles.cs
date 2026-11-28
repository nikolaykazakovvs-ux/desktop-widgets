using System.Windows;
using System.Windows.Markup;

namespace LimitsWidget
{
    // Меню карточки и трея. Навигация и открытие подменю управляются штатным MenuItem.
    static class MenuStyles
    {
        const string NS = "xmlns='http://schemas.microsoft.com/winfx/2006/xaml/presentation' xmlns:x='http://schemas.microsoft.com/winfx/2006/xaml'";

        const string MenuXaml =
@"<Style %NS% TargetType='ContextMenu'>
  <Setter Property='OverridesDefaultStyle' Value='True'/>
  <Setter Property='SnapsToDevicePixels' Value='True'/>
  <Setter Property='HasDropShadow' Value='True'/>
  <Setter Property='Template'>
    <Setter.Value>
      <ControlTemplate TargetType='ContextMenu'>
        <Border Background='%BG%' BorderBrush='%BORDER%' BorderThickness='1' CornerRadius='8' Padding='0,4' Margin='0,0,10,10'>
          <Border.Effect><DropShadowEffect BlurRadius='12' ShadowDepth='3' Direction='270' Opacity='0.28'/></Border.Effect>
          <StackPanel IsItemsHost='True' KeyboardNavigation.DirectionalNavigation='Cycle'/>
        </Border>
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
          <Border x:Name='bd' Background='Transparent' CornerRadius='5' Padding='8,6' Margin='4,0'>
            <Grid>
              <Grid.ColumnDefinitions>
                <ColumnDefinition Width='18'/><ColumnDefinition Width='*'/>
                <ColumnDefinition Width='Auto'/><ColumnDefinition Width='14'/>
              </Grid.ColumnDefinitions>
              <TextBlock x:Name='mark' Text='✓' Visibility='Hidden'/>
              <ContentPresenter Grid.Column='1' ContentSource='Header' VerticalAlignment='Center' RecognizesAccessKey='False'/>
              <TextBlock Grid.Column='2' Text='{TemplateBinding InputGestureText}' Margin='8,0,0,0' VerticalAlignment='Center'/>
              <TextBlock x:Name='arrow' Grid.Column='3' Text='›' HorizontalAlignment='Right' Visibility='Hidden'/>
            </Grid>
          </Border>
          <Popup x:Name='PART_Popup' IsOpen='{Binding IsSubmenuOpen, RelativeSource={RelativeSource TemplatedParent}}'
                 Placement='Right' PlacementTarget='{Binding RelativeSource={RelativeSource TemplatedParent}}'
                 AllowsTransparency='True' Focusable='False'>
            <Border Background='%BG%' BorderBrush='%BORDER%' BorderThickness='1' CornerRadius='6' Padding='0,4'>
              <ScrollViewer VerticalScrollBarVisibility='Auto' HorizontalScrollBarVisibility='Disabled' CanContentScroll='True'>
                <ItemsPresenter x:Name='ItemsPresenter' KeyboardNavigation.DirectionalNavigation='Cycle'/>
              </ScrollViewer>
            </Border>
          </Popup>
        </Grid>
        <ControlTemplate.Triggers>
          <Trigger Property='IsHighlighted' Value='True'>
            <Setter TargetName='bd' Property='Background' Value='%HOVER%'/>
          </Trigger>
          <Trigger Property='IsChecked' Value='True'><Setter TargetName='mark' Property='Visibility' Value='Visible'/></Trigger>
          <Trigger Property='HasItems' Value='True'><Setter TargetName='arrow' Property='Visibility' Value='Visible'/></Trigger>
          <Trigger Property='IsEnabled' Value='False'><Setter TargetName='bd' Property='Opacity' Value='0.45'/></Trigger>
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

        public static Style Menu(Theme t) { return Parse(MenuXaml, t); }
        public static Style Item(Theme t) { return Parse(ItemXaml, t); }
        public static Style Separator(Theme t) { return Parse(SeparatorXaml, t); }

        static Style Parse(string xaml, Theme t)
        {
            string s = xaml.Replace("%NS%", NS)
                .Replace("%BG%", Theme.Hex(t.MenuBg.Color))
                .Replace("%BORDER%", Theme.Hex(t.CardBorder.Color))
                .Replace("%TEXT%", Theme.Hex(t.Text.Color))
                .Replace("%HOVER%", Theme.Hex(t.Hover.Color))
                .Replace("%SEP%", Theme.Hex(t.Separator.Color));
            return (Style)XamlReader.Parse(s);
        }
    }
}
