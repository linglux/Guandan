using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Animation;
using Guandan.Models;
using Guandan.ViewModels;

namespace Guandan.Views;

public partial class GameView : UserControl
{
    private static readonly TimeSpan FlightTime = TimeSpan.FromMilliseconds(380);

    public GameView()
    {
        InitializeComponent();
        DataContextChanged += (_, change) =>
        {
            if (change.OldValue is GameViewModel oldGame) oldGame.PlayAiAnimation = null;
            if (change.NewValue is GameViewModel game) game.PlayAiAnimation = AnimateAiCards;
        };
    }

    private async Task AnimateAiCards(Seat seat, CancellationToken token)
    {
        var source = seat switch { Seat.Partner => PartnerSeat, Seat.Right => RightSeat, _ => LeftSeat };
        UpdateLayout();
        if (PlayedCardStrip.ActualWidth <= 0 || source.ActualWidth <= 0) return;

        var origin = source.TranslatePoint(new Point(source.ActualWidth / 2, source.ActualHeight / 2), PlayedCardStrip);
        var offset = origin - new Point(PlayedCardStrip.ActualWidth / 2, PlayedCardStrip.ActualHeight / 2);
        var translate = new TranslateTransform();
        var scale = new ScaleTransform(1, 1);
        var transforms = new TransformGroup();
        transforms.Children.Add(scale);
        transforms.Children.Add(translate);
        PlayedCardStrip.RenderTransform = transforms;

        var done = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var opacity = new DoubleAnimation(0.28, 1, FlightTime);
        opacity.Completed += (_, _) => done.TrySetResult();
        PlayedCardStrip.BeginAnimation(OpacityProperty, opacity);
        translate.BeginAnimation(TranslateTransform.XProperty, Ease(offset.X, 0));
        translate.BeginAnimation(TranslateTransform.YProperty, Ease(offset.Y, 0));
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, Ease(0.52, 1));
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, Ease(0.52, 1));
        try
        {
            await done.Task.WaitAsync(FlightTime + TimeSpan.FromMilliseconds(250), token);
        }
        catch (TimeoutException) { }
        finally
        {
            PlayedCardStrip.BeginAnimation(OpacityProperty, null);
            PlayedCardStrip.RenderTransform = Transform.Identity;
        }
    }

    private static DoubleAnimation Ease(double from, double to) => new(from, to, FlightTime)
    {
        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }
    };
}
