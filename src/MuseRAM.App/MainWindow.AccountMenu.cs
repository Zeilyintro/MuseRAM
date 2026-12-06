using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;
using Point = System.Windows.Point;
using Button = System.Windows.Controls.Button;
using Panel = System.Windows.Controls.Panel;

namespace MuseRAM.App;

// Sidebar footer account entry and its menu (user-confirmed design, 2026-12-05). The menu is
// drawn in-window on MenuLayer rather than in a Popup: submenus, the safe triangle and click-away
// all stay inside one visual tree. Login and sync items arrive with the sync feature.
public partial class MainWindow
{
    private const double AccountMenuCollapsedWidth = 248;
    private const double AccountMenuMinExpandedWidth = 232;
    private const double SubmenuGap = 8;

    private readonly MenuAim _menuAim = new();
    private readonly DispatcherTimer _submenuSwitchTimer = new() { Interval = MenuAim.SwitchDelay };
    private Button? _openSubmenuItem;
    private Button? _hoveredMenuItem;
    private bool _accountMenuOpen;

    private void InitializeAccountMenu()
    {
        AccountNameText.Text = Environment.MachineName;
        _submenuSwitchTimer.Tick += (_, _) =>
        {
            _submenuSwitchTimer.Stop();
            // The pointer rested inside the triangle: it is no longer heading anywhere.
            _menuAim.Settle();
            HoverMenuItem(_hoveredMenuItem);
        };
        foreach (var item in AccountMenuItems.Children.OfType<Button>())
        {
            item.MouseEnter += (_, _) =>
            {
                _hoveredMenuItem = item;
                HoverMenuItem(item);
            };
        }
        AccountMenuLanguageItem.Click += (_, _) => OpenSubmenuFromKeyboard(AccountMenuLanguageItem);
        AccountMenuHelpItem.Click += (_, _) => OpenSubmenuFromKeyboard(AccountMenuHelpItem);
        foreach (var submenu in new[] { LanguageSubmenu, HelpSubmenu })
            submenu.MouseEnter += (_, _) => _submenuSwitchTimer.Stop();
        MenuLayer.PreviewMouseMove += (_, e) => _menuAim.Track(e.GetPosition(MenuLayer));
        MenuLayer.PreviewKeyDown += AccountMenu_OnPreviewKeyDown;
        Deactivated += (_, _) => CloseAccountMenu(animate: false);
        FullShell.SizeChanged += (_, _) => CloseAccountMenu(animate: false);
        PreviewKeyDown += (_, e) =>
        {
            if (!_accountMenuOpen || e.Key != Key.Escape) return;
            e.Handled = true;
            CloseAccountMenu(animate: true);
            AccountButton.Focus();
        };
    }

    private void AccountButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_accountMenuOpen) CloseAccountMenu(animate: true);
        else OpenAccountMenu();
    }

    private void OpenAccountMenu()
    {
        HideNavBubble();
        _accountMenuOpen = true;
        _menuAim.Reset();
        AccountButton.Tag = "MenuOpen";
        MenuLayer.Visibility = Visibility.Visible;

        var width = _sidebarCollapsed
            ? AccountMenuCollapsedWidth
            : Math.Max(AccountMenuMinExpandedWidth, AccountButton.ActualWidth);
        AccountMenu.Width = width;
        AccountMenu.Measure(new System.Windows.Size(width, double.PositiveInfinity));
        var height = AccountMenu.DesiredSize.Height;
        var button = AccountButton.TranslatePoint(new Point(0, 0), MenuLayer);
        // Expanded: above the entry, same left edge. Collapsed: beside the avatar, bottoms aligned.
        var left = _sidebarCollapsed ? button.X + AccountButton.ActualWidth + 10 : button.X;
        var top = _sidebarCollapsed ? button.Y + AccountButton.ActualHeight - height : button.Y - 6 - height;
        Canvas.SetLeft(AccountMenu, Math.Round(left));
        Canvas.SetTop(AccountMenu, Math.Round(Math.Max(8, top)));
        PopMotion.Play(AccountMenu, upward: true);
    }

    private void CloseAccountMenu(bool animate)
    {
        if (!_accountMenuOpen) return;
        _accountMenuOpen = false;
        _submenuSwitchTimer.Stop();
        _hoveredMenuItem = null;
        AccountButton.Tag = null;
        OpenSubmenu(null);
        if (animate)
        {
            PopMotion.PlayExit(AccountMenu, () =>
            {
                if (!_accountMenuOpen) MenuLayer.Visibility = Visibility.Collapsed;
            });
        }
        else
        {
            MenuLayer.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>Clicks outside the menu close it; the click itself still reaches its target.</summary>
    private void CloseAccountMenuOnOutsideClick(DependencyObject source)
    {
        if (!_accountMenuOpen) return;
        if (IsDescendantOf(source, MenuLayer) || IsDescendantOf(source, AccountButton)) return;
        CloseAccountMenu(animate: true);
    }

    private Border? SubmenuFor(Button? item) =>
        ReferenceEquals(item, AccountMenuLanguageItem) ? LanguageSubmenu
        : ReferenceEquals(item, AccountMenuHelpItem) ? HelpSubmenu
        : null;

    private void HoverMenuItem(Button? item)
    {
        _submenuSwitchTimer.Stop();
        if (item is null || !_accountMenuOpen) return;
        if (_openSubmenuItem is { } open && !ReferenceEquals(open, item) &&
            SubmenuFor(open) is { } submenu && _menuAim.IsHeadingToward(SubmenuBounds(submenu)))
        {
            // Crossing a sibling on the way to the open submenu: decide once the pointer rests.
            _submenuSwitchTimer.Start();
            return;
        }
        OpenSubmenu(SubmenuFor(item) is null ? null : item);
    }

    private static Rect SubmenuBounds(FrameworkElement submenu) =>
        new(Canvas.GetLeft(submenu), Canvas.GetTop(submenu), submenu.ActualWidth, submenu.ActualHeight);

    private void OpenSubmenu(Button? parent)
    {
        if (ReferenceEquals(parent, _openSubmenuItem)) return;
        if (_openSubmenuItem is { } previous && SubmenuFor(previous) is { } previousMenu)
        {
            previous.Tag = null;
            previousMenu.Visibility = Visibility.Collapsed;
        }
        _openSubmenuItem = null;
        if (parent is null || SubmenuFor(parent) is not { } submenu) return;

        if (ReferenceEquals(submenu, LanguageSubmenu)) RebuildLanguageSubmenu();
        parent.Tag = "SubmenuOpen";
        submenu.Visibility = Visibility.Visible;
        submenu.Measure(new System.Windows.Size(double.PositiveInfinity, double.PositiveInfinity));
        var item = parent.TranslatePoint(new Point(0, 0), MenuLayer);
        var left = Canvas.GetLeft(AccountMenu) + AccountMenu.ActualWidth + SubmenuGap;
        // Its first item lines up with the parent item (menu padding 6 + border 1).
        var top = item.Y - 7;
        top = Math.Min(top, MenuLayer.ActualHeight - submenu.DesiredSize.Height - 8);
        Canvas.SetLeft(submenu, Math.Round(left));
        Canvas.SetTop(submenu, Math.Round(Math.Max(8, top)));
        _openSubmenuItem = parent;
        PopMotion.Play(submenu, upward: false);
    }

    // Click / Enter on a submenu parent opens the submenu at once (keyboard and touch path).
    private void OpenSubmenuFromKeyboard(Button parent)
    {
        _submenuSwitchTimer.Stop();
        OpenSubmenu(parent);
        if (!InputModality.GetIsKeyboardMode(this)) return;
        if (SubmenuFor(parent) is { Child: Panel items } &&
            items.Children.OfType<Button>().FirstOrDefault() is { } first)
        {
            _ = Dispatcher.BeginInvoke(() => first.Focus(), DispatcherPriority.Input);
        }
    }

    private void AccountMenu_OnPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (Keyboard.FocusedElement is not Button focused) return;
        if (e.Key == Key.Right && SubmenuFor(focused) is not null)
        {
            e.Handled = true;
            OpenSubmenuFromKeyboard(focused);
        }
        else if (e.Key == Key.Left && _openSubmenuItem is { } parent && SubmenuFor(parent) is { } submenu &&
                 IsDescendantOf(focused, submenu))
        {
            e.Handled = true;
            OpenSubmenu(null);
            parent.Focus();
        }
    }

    private void RebuildLanguageSubmenu()
    {
        LanguageSubmenuItems.Children.Clear();
        foreach (var option in UiLanguageCatalog.Options)
        {
            var current = option.Language == _uiLanguage;
            var check = new System.Windows.Shapes.Path
            {
                Style = (Style)FindResource("MenuIconStyle"),
                Data = (System.Windows.Media.Geometry)FindResource("IconCheck"),
                Opacity = current ? 1 : 0
            };
            check.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "AccentBrush");
            var label = new TextBlock { Text = option.DisplayName, Style = (Style)FindResource("MenuLabelStyle") };
            var row = new Grid();
            row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            row.ColumnDefinitions.Add(new ColumnDefinition());
            Grid.SetColumn(label, 1);
            row.Children.Add(check);
            row.Children.Add(label);
            var button = new Button { Style = (Style)FindResource("FloatingMenuItemStyle"), Content = row };
            var chosen = option;
            button.Click += (_, _) =>
            {
                CloseAccountMenu(animate: true);
                // The settings combo box owns persistence and rollback.
                if (chosen.Language != _uiLanguage) LanguageBox.SelectedItem = chosen;
            };
            LanguageSubmenuItems.Children.Add(button);
        }
    }

    private void AccountMenuSettings_OnClick(object sender, RoutedEventArgs e)
    {
        CloseAccountMenu(animate: false);
        OpenSettings(category: null);
    }

    private void AccountMenuAbout_OnClick(object sender, RoutedEventArgs e)
    {
        CloseAccountMenu(animate: false);
        OpenSettings("About");
    }

    private void AccountMenuExit_OnClick(object sender, RoutedEventArgs e)
    {
        CloseAccountMenu(animate: false);
        ExitApplication();
    }

    private void HelpUserGuide_OnClick(object sender, RoutedEventArgs e)
    {
        CloseAccountMenu(animate: true);
        OpenExternal(UpdateConfiguration.RepositoryUrl + "#readme");
    }

    private void HelpCheckUpdates_OnClick(object sender, RoutedEventArgs e)
    {
        CloseAccountMenu(animate: false);
        OpenSettings("Updates");
        CheckUpdate_OnClick(CheckUpdateButton, new RoutedEventArgs());
    }

    private void HelpFeedback_OnClick(object sender, RoutedEventArgs e)
    {
        CloseAccountMenu(animate: true);
        OpenExternal(UpdateConfiguration.RepositoryUrl + "/issues");
    }

    private static void OpenExternal(string url) =>
        _ = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
}
