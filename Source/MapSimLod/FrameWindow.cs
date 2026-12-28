namespace MapSimLod;

internal enum Mode { Diagnostics, Quality, Balance, Performance }

internal sealed class FrameWindow
{
    readonly double[] values=new double[600];
    readonly double[] temp=new double[600];
    int written,index;
    double bad,good;
    internal bool Reduced {get; private set;}
    internal double P95,P99,Fps;
    internal int Slow,VerySlow;

    internal void Sample(double ms)
    {
        if(!double.IsFinite(ms) || ms<=0)return;
        values[index++]=ms;
        if(index==values.Length)index=0;
        written=Math.Min(written+1,values.Length);
    }
    internal void Measure(double seconds,bool automatic)
    {
        if(written==0)return;
        Array.Copy(values,temp,written);
        Array.Sort(temp,0,written);
        P95=temp[(int)Math.Ceiling(written*.95)-1];
        P99=temp[(int)Math.Ceiling(written*.99)-1];
        double sum=0;Slow=VerySlow=0;
        for(int i=0;i<written;i++){
            sum+=temp[i];if(temp[i]>50)Slow++;if(temp[i]>100)VerySlow++;
        }
        Fps=1000*written/sum;
        if(!automatic){Reduced=false;bad=good=0;return;}
        bad=P95>22 ? bad+seconds : 0;
        good=P95<17 ? good+seconds : 0;
        if(bad>=5)Reduced=true;
        if(good>=15)Reduced=false;
    }
    internal static bool NeedFull(Mode mode,bool guest,bool revisiting,bool pocket,bool forced) =>
        forced || !guest || pocket || !revisiting || mode is Mode.Diagnostics or Mode.Quality;
    internal static bool Lite(Mode mode,bool reduced) =>
        mode==Mode.Performance || mode==Mode.Balance && reduced;
}
