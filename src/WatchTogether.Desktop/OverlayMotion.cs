using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;

namespace WatchTogether.Desktop;

// One timer per visible transition. A replacement starts at the current values.
internal sealed class OverlayMotion
{
    readonly Control view;
    readonly ScaleTransform scale=new();
    readonly TranslateTransform slide=new();
    readonly bool drawer;
    int generation;
    bool showing;
    public OverlayMotion(Control view,bool drawer=false)
    {
        this.view=view;
        this.drawer=drawer;
        view.RenderTransform=drawer?slide:scale;
        view.Opacity=0;
    }
    public void Show(int duration=0)=>Animate(true,duration);
    public void Hide() { if(showing) Animate(false,0); }
    public void Reset() { generation++; showing=false; view.Opacity=0; view.IsVisible=false; }
    async void Animate(bool enter,int duration)
    {
        showing=enter;
        var id=++generation;
        double from=view.Opacity;
        int ms=drawer?180:enter?120:280;
        view.IsVisible=true;
        var watch=System.Diagnostics.Stopwatch.StartNew();
        while(id==generation)
        {
            double t=Math.Min(1,watch.Elapsed.TotalMilliseconds/ms);
            double a=from+((enter?1:0)-from)*(1-Math.Pow(1-t,3));
            view.Opacity=a;
            if(drawer) slide.Y=(OperatingSystem.IsMacOS() ? 10 : 18)*(1-a);
            else scale.ScaleX=scale.ScaleY=.96+.04*a;
            if(t>=1) break;
            await Task.Delay(15);
        }
        if(id!=generation) return;
        if(!enter) view.IsVisible=false;
        else if(duration>0)
        {
            await Task.Delay(duration);
            if(id==generation) Hide();
        }
    }
}
