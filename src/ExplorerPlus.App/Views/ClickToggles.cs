using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Automation.Provider;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace ExplorerPlus.App.Views;

public sealed class ClickToggleButton : ToggleButton
{
    static ClickToggleButton() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(ClickToggleButton), new FrameworkPropertyMetadata(typeof(ToggleButton)));

    // the theme's styles are keyed by the base type; an explicit Style still wins
    public ClickToggleButton() => SetResourceReference(StyleProperty, typeof(ToggleButton));

    internal void ClickFromAutomation() => OnClick();

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ClickToggleButton owner) : ToggleButtonAutomationPeer(owner), IToggleProvider
    {
        // WPF's own Toggle flips IsChecked without a Click, so nothing would run (I31)
        void IToggleProvider.Toggle()
        {
            if (!IsEnabled()) throw new ElementNotEnabledException();
            owner.ClickFromAutomation();
        }
    }
}

public sealed class ClickCheckBox : CheckBox
{
    static ClickCheckBox() =>
        DefaultStyleKeyProperty.OverrideMetadata(typeof(ClickCheckBox), new FrameworkPropertyMetadata(typeof(CheckBox)));

    public ClickCheckBox() => SetResourceReference(StyleProperty, typeof(CheckBox));

    internal void ClickFromAutomation() => OnClick();

    protected override AutomationPeer OnCreateAutomationPeer() => new Peer(this);

    private sealed class Peer(ClickCheckBox owner) : CheckBoxAutomationPeer(owner), IToggleProvider
    {
        void IToggleProvider.Toggle()
        {
            if (!IsEnabled()) throw new ElementNotEnabledException();
            owner.ClickFromAutomation();
        }
    }
}
