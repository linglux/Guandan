using System.Windows;
using System.Windows.Controls;

namespace Guandan.Views;

public partial class CardTile : UserControl
{
    public static readonly DependencyProperty RankTextProperty = DependencyProperty.Register(
        nameof(RankText), typeof(string), typeof(CardTile), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty SymbolProperty = DependencyProperty.Register(
        nameof(Symbol), typeof(string), typeof(CardTile), new PropertyMetadata(string.Empty));

    public static readonly DependencyProperty IsRedProperty = DependencyProperty.Register(
        nameof(IsRed), typeof(bool), typeof(CardTile), new PropertyMetadata(false));

    public static readonly DependencyProperty IsWildProperty = DependencyProperty.Register(
        nameof(IsWild), typeof(bool), typeof(CardTile), new PropertyMetadata(false));

    public static readonly DependencyProperty IsJokerProperty = DependencyProperty.Register(
        nameof(IsJoker), typeof(bool), typeof(CardTile), new PropertyMetadata(false));

    public static readonly DependencyProperty IsBackProperty = DependencyProperty.Register(
        nameof(IsBack), typeof(bool), typeof(CardTile), new PropertyMetadata(false));

    public static readonly DependencyProperty IsInHandProperty = DependencyProperty.Register(
        nameof(IsInHand), typeof(bool), typeof(CardTile), new PropertyMetadata(false));

    public static readonly DependencyProperty ShowCenterSuitProperty = DependencyProperty.Register(
        nameof(ShowCenterSuit), typeof(bool), typeof(CardTile), new PropertyMetadata(true));

    public bool IsInHand
    {
        get => (bool)GetValue(IsInHandProperty);
        set => SetValue(IsInHandProperty, value);
    }

    public bool ShowCenterSuit
    {
        get => (bool)GetValue(ShowCenterSuitProperty);
        set => SetValue(ShowCenterSuitProperty, value);
    }

    public CardTile() => InitializeComponent();

    public string RankText
    {
        get => (string)GetValue(RankTextProperty);
        set => SetValue(RankTextProperty, value);
    }

    public string Symbol
    {
        get => (string)GetValue(SymbolProperty);
        set => SetValue(SymbolProperty, value);
    }

    public bool IsRed
    {
        get => (bool)GetValue(IsRedProperty);
        set => SetValue(IsRedProperty, value);
    }

    public bool IsWild
    {
        get => (bool)GetValue(IsWildProperty);
        set => SetValue(IsWildProperty, value);
    }

    public bool IsJoker
    {
        get => (bool)GetValue(IsJokerProperty);
        set => SetValue(IsJokerProperty, value);
    }

    public bool IsBack
    {
        get => (bool)GetValue(IsBackProperty);
        set => SetValue(IsBackProperty, value);
    }
}
