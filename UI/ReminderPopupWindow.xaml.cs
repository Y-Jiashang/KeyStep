using System.Windows;
using System.Windows.Media.Animation;
using KeyStep.Core;

namespace KeyStep.UI;

public partial class ReminderPopupWindow : Window
{
    /// <summary>点击“知道了”。</summary>
    public Action? OnAck;

    /// <summary>点击“延后”。</summary>
    public Action? OnSnooze;

    /// <summary>喝水弹窗点击“已喝一杯”。</summary>
    public Action? OnDrink;

    public ReminderPopupWindow(HealthKind kind, string title, string message, int snoozeMinutes)
    {
        InitializeComponent();

        TitleText.Text = title;
        MessageText.Text = message;
        IconText.Text = kind switch
        {
            HealthKind.Water => "💧",
            HealthKind.Eye => "👀",
            _ => "🧘"
        };

        int m = snoozeMinutes <= 0 ? 5 : snoozeMinutes;
        BtnSnooze.Content = $"延后 {m} 分钟";
        BtnDrink.Visibility = kind == HealthKind.Water ? Visibility.Visible : Visibility.Collapsed;

        Loaded += (_, _) => PositionBottomRight();
    }

    private void PositionBottomRight()
    {
        try
        {
            var work = SystemParameters.WorkArea;
            Left = work.Right - ActualWidth - 12;
            Top = work.Bottom - ActualHeight - 12;
        }
        catch { }

        Opacity = 0;
        BeginAnimation(OpacityProperty,
            new DoubleAnimation(0, 1, TimeSpan.FromMilliseconds(180)));
    }

    private void Ok_Click(object sender, RoutedEventArgs e)
    {
        OnAck?.Invoke();
        Close();
    }

    private void Snooze_Click(object sender, RoutedEventArgs e)
    {
        OnSnooze?.Invoke();
        Close();
    }

    private void Drink_Click(object sender, RoutedEventArgs e)
    {
        OnDrink?.Invoke();
        Close();
    }
}
