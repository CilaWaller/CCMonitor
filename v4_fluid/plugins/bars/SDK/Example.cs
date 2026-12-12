using System;
using System.Collections.Generic;
using CCMonitor.V4.Prototype.Services;
using static CCMonitor.V4.Prototype.Services.TaskbarBarWindow;
public sealed class BarPlugin : IBarPlugin
{
    public int ApiVersion => 1;
    public int[] Render(IntPtr dc,List<TileData> tiles,TileMetrics m,string flagCode,BarStyleSpec style,bool light)
    {
        var pixels=new int[m.Width*m.Height];
        int x=m.Outer;
        foreach(var tile in tiles){
            int h=m.Height-2*m.Outer;
            FillRoundRectAt(pixels,m.Width,m.Height,x,m.Outer,m.TileWidth,h,6,0x473273,232);
            string text=tile.Label+" "+tile.Value;
            int font=Math.Max(6,h/3);
            while(font>6 && Measure(text,font,"Segoe UI")>m.TileWidth-8)font--;
            DrawText(pixels,m.Width,m.Height,dc,text,font,x+4,m.Height/2-font*2/3,-1,255,"Segoe UI");
            x+=m.TileWidth+m.Gap;
        }
        return pixels;
    }
}
