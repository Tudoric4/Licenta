using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using Wpf.Ui.Controls;

namespace Licenta.Views;

/// <summary>
/// An <see cref="InfoBar"/> for messages to the user: it opens by itself while it has a
/// message and, unlike the base control, is visible to UI Automation, so screen readers
/// announce errors and confirmations.
/// </summary>
public sealed class MessageBar : InfoBar
{
    public MessageBar()
    {
        IsClosable = false;
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new MessageBarAutomationPeer(this);

    protected override void OnPropertyChanged(DependencyPropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);

        if (e.Property != MessageProperty)
        {
            return;
        }

        bool hasMessage = !string.IsNullOrEmpty(e.NewValue as string);
        SetCurrentValue(IsOpenProperty, hasMessage);
        if (hasMessage)
        {
            UIElementAutomationPeer.FromElement(this)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
        }
    }

    private sealed class MessageBarAutomationPeer(MessageBar owner) : FrameworkElementAutomationPeer(owner)
    {
        protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.Text;

        protected override string GetClassNameCore() => nameof(MessageBar);

        // Nothing is reported while the bar is hidden, for example behind the lock screen.
        protected override string GetNameCore()
        {
            var bar = (MessageBar)Owner;
            return bar.IsVisible && bar.IsOpen ? bar.Message ?? string.Empty : string.Empty;
        }

        protected override bool IsControlElementCore() => true;

        protected override bool IsContentElementCore() => true;

        protected override bool IsOffscreenCore()
        {
            var bar = (MessageBar)Owner;
            return !bar.IsOpen || !bar.IsVisible || base.IsOffscreenCore();
        }

        protected override AutomationLiveSetting GetLiveSettingCore() =>
            ((MessageBar)Owner).Severity == InfoBarSeverity.Error ? AutomationLiveSetting.Assertive : AutomationLiveSetting.Polite;

        // The texts inside the template would only repeat the name.
        protected override List<AutomationPeer> GetChildrenCore() => [];
    }
}
