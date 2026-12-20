using Avalonia.Controls;

namespace WatchTogether.Desktop;

public partial class TransportBar : UserControl
{
    public TransportBar()
    {
        InitializeComponent();
        SizeChanged+=(_,e)=>{
            var wrap=e.NewSize.Width<720;
            Grid.SetRow(RightGroup,wrap?1:0);
            Grid.SetColumn(RightGroup,wrap?0:1);
        };
    }
}
