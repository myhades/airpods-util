using AirPodsUtility;

internal static class BatteryArcChecks
{
    internal static void Run()
    {
        foreach (bool light in new[] {false,true})
        foreach (int height in new[] {52,65,78,104,156})
        {
            int width = (int)Math.Round(height*235d/52);
            byte[] pristine = new byte[width*height*4];
            var ink = new InkTransition(pristine,width,height);
            var arc = new BatteryArc(width,height,light);
            arc.Update(pristine,80,0,true);
            Check(arc.Percent(0)==0 && arc.Percent(150)>40);
            double a=arc.Percent(150);
            arc.Update(pristine,10,150,true);
            Check(arc.Percent(150)==a && arc.Percent(250)<a);

            int top=((int)Math.Round(height*10d/52)*width+width-height/2)*4;
            int center=(height/2*width+width-height/2)*4;
            var digits = new byte[pristine.Length];
            for (int dy=-3;dy<=3;dy++)
            for (int dx=-3;dx<=0;dx++)
                digits[center+4*(dy*width+dx)+3]=255;
            ink.UpdateContent(digits,InkPart.Accessory,0,true,true,80,light);
            Check(ink.At(0).All(x=>x==0));
            Check(ink.At(90)[center+7]>0); // blurred into the adjacent pixel
            var empty = new byte[pristine.Length];
            ink.UpdateContent(empty,InkPart.Accessory,150,true,true,10,light);
            ink.At(651);
            Check(ink.Active==InkPart.None && ink.Animating);
            var red=ink.At(810);
            Check(red[top+2]>red[top+1] && !ink.Animating);
            ink.UpdateContent(digits,InkPart.Accessory,820,true,true,100,light);
            var mid=ink.At(940);
            Check(mid[center+3] is > 0 and < 255 && mid[center+7]==0);
            var full=ink.At(1500);
            Check(full[top+1]>full[top+2] && !ink.Animating);
            ink.UpdateContent(empty,InkPart.Accessory,1600,true,false,null,light);
            Check(ink.At(1690)[center+7]>0 && ink.Frame[top+3]>0);
            Check(ink.At(2300).All(x=>x==0) && !ink.Animating);
            ink.UpdateContent(digits,InkPart.Accessory,2400,false,true,0,light);
            Check(!ink.Animating && ink.Frame[top+3]==0 && ink.Frame[center+3]==255);
            var first = new InkTransition(digits,width,height);
            first.UpdateContent(digits,InkPart.Accessory,0,true,true,50,light);
            Check(first.Frame.All(x=>x==0) && first.At(90)[center+7]>0);
        }
        Console.WriteLine("Passed battery arc retargeting, overlap, visibility, colors and reduced motion at five scales");
    }

    private static void Check(bool ok, [System.Runtime.CompilerServices.CallerLineNumber] int line=0)
    {
        if (!ok) throw new Exception($"Battery animation failed at {line}");
    }
}
