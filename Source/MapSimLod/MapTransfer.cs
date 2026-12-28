using System.Security.Cryptography;

namespace MapSimLod;

// A transfer is scoped to one slot and one map generation. A fresh token on
// every retry prevents delayed chunks from completing a newer snapshot.
internal sealed class MapTransfer
{
    internal const int Chunk = 12000, Limit = 32 * 1024 * 1024;
    internal const int Timeout = 12000;
    internal const int MaxAttempts = 4;
    internal readonly record struct Key(int Parent,int Map,string Token)
    {
        public override string ToString() => $"{Parent}|{Map}|{Token}";
    }
    sealed class Outgoing
    {
        public required Key Key;
        public string? Text;
        public int Attempts, Next;
        public bool Ready;
        public long Due;
    }
    sealed class Buffer
    {
        public required Key Key;
        public required string[] Parts;
        public required string Digest;
        public int Size, Count;
        public long Expires;
    }
    readonly Dictionary<(int slot,int parent),Outgoing> sending=new();
    readonly Dictionary<int,Buffer> receiving=new();
    readonly Dictionary<int,(Key key,long until)> expected=new();
    readonly Action<int,string> send;
    readonly Action<string> reply;
    readonly Func<int,int,bool> live;
    readonly Func<int,int,string?> capture;
    readonly Func<int,int,string,bool> restore;
    readonly Action<string> warn;
    internal MapTransfer(Action<int,string> send,Action<string> reply,Func<int,int,bool> live,
        Func<int,int,string?> capture,Func<int,int,string,bool> restore,Action<string> warn)
    {
        this.send=send; this.reply=reply; this.live=live; this.capture=capture; this.restore=restore; this.warn=warn;
    }
    internal int Pending => sending.Count;
    internal int Partial => expected.Count;
    internal void Clear(){sending.Clear();receiving.Clear();expected.Clear();}
    internal void Disconnect(int slot)
    {
        foreach(var k in sending.Keys.Where(k=>k.slot==slot).ToArray()) sending.Remove(k);
    }
    internal void Forget(int parent)
    {
        receiving.Remove(parent); expected.Remove(parent);
        foreach(var k in sending.Keys.Where(k=>k.parent==parent).ToArray()) sending.Remove(k);
    }
    internal void Offer(int slot,int parent,int map,string? text,long now)
    {
        if(parent<0 || map<0 || slot<0) return;
        if(sending.TryGetValue((slot,parent),out var prior) && prior.Key.Map==map) return;
        var o=new Outgoing{Key=new(parent,map,""),Text=text};
        sending[(slot,parent)]=o;
        Start(slot,o,now);
    }
    void Start(int slot,Outgoing o,long now)
    {
        o.Key=o.Key with {Token=Guid.NewGuid().ToString("N")};
        o.Ready=false;o.Next=0;o.Attempts++;o.Due=now+Timeout;
        send(slot,$"offer|{o.Key}");
    }
    static bool Parse(string[] fields,out Key key)
    {
        key=default;
        if(fields.Length<4 || !int.TryParse(fields[1],out int p) || p<0 ||
           !int.TryParse(fields[2],out int m) || m<0 || !Guid.TryParseExact(fields[3],"N",out _))return false;
        key=new(p,m,fields[3]);return true;
    }
    internal void Reply(int slot,string msg)
    {
        var f=msg.Split('|');
        if(f.Length!=4 || !Parse(f,out var k) || !sending.TryGetValue((slot,k.Parent),out var o) || o.Key!=k)return;
        if(f[0]=="ack")sending.Remove((slot,k.Parent));
        else if(f[0]=="ready" && o.Next==0)o.Ready=true;
    }
    static string Digest(string text)=>Convert.ToHexString(SHA256.HashData(System.Text.Encoding.ASCII.GetBytes(text)));
    internal void Pump(long now)
    {
        foreach(var p in expected.Where(x=>now>=x.Value.until).Select(x=>x.Key).ToArray())expected.Remove(p);
        foreach(var p in receiving.Where(x=>now>=x.Value.Expires).Select(x=>x.Key).ToArray())receiving.Remove(p);
        foreach(var pair in sending.ToArray())
        {
            var o=pair.Value;var k=o.Key;int slot=pair.Key.slot;
            try
            {
                if(!live(k.Parent,k.Map)){sending.Remove(pair.Key);continue;}
                if(now>=o.Due)
                {
                    if(o.Attempts>=MaxAttempts){sending.Remove(pair.Key);warn($"No ACK slot={slot} parent={k.Parent} map={k.Map}");}
                    else Start(slot,o,now);
                    continue;
                }
                if(!o.Ready)continue;
                o.Text??=capture(k.Parent,k.Map);
                if(o.Text==null)continue;
                if(o.Text.Length is 0 or >Limit){sending.Remove(pair.Key);warn($"Invalid snapshot length parent={k.Parent}");continue;}
                if(o.Next==0)send(slot,$"begin|{k}|{o.Text.Length}|{Digest(o.Text)}");
                for(int n=0;n<8 && o.Next<o.Text.Length;n++)
                {
                    int len=Math.Min(Chunk,o.Text.Length-o.Next);
                    send(slot,$"part|{k}|{o.Next/Chunk}|{o.Text.Substring(o.Next,len)}");
                    o.Next+=len;
                }
                o.Due=now+Timeout;
                if(o.Next==o.Text.Length)o.Ready=false;
            }
            catch(Exception e){o.Ready=false;o.Due=now+Timeout;warn($"Transfer slot={slot} parent={k.Parent}: {e}");}
        }
    }
    internal void Receive(string msg,long now)
    {
        if(msg.Length>Chunk+256)return;
        var f=msg.Split('|');
        if(!Parse(f,out var k))return;
        if(f[0]=="offer" && f.Length==4)
        {
            receiving.Remove(k.Parent);
            expected.Remove(k.Parent);
            if(live(k.Parent,k.Map))reply($"ack|{k}");
            else {expected[k.Parent]=(k,now+Timeout); reply($"ready|{k}");}
            return;
        }
        if(f.Length!=6 || !expected.TryGetValue(k.Parent,out var active) || active.key!=k)return;
        if(f[0]=="begin" && int.TryParse(f[4],out int size) && size is >0 and <=Limit && f[5].Length==64)
        {
            if(live(k.Parent,k.Map)){expected.Remove(k.Parent);reply($"ack|{k}");return;}
            receiving[k.Parent]=new Buffer{Key=k,Size=size,Parts=new string[(size+Chunk-1)/Chunk],Digest=f[5],Expires=now+Timeout};
            return;
        }
        if(f[0]!="part" || !receiving.TryGetValue(k.Parent,out var b) || b.Key!=k ||
            !int.TryParse(f[4],out int i) || i<0 || i>=b.Parts.Length || b.Parts[i]!=null ||
            f[5].Length!=Math.Min(Chunk,b.Size-i*Chunk))return;
        expected[k.Parent]=(k,now+Timeout);
        b.Parts[i]=f[5];b.Expires=now+Timeout;
        if(++b.Count!=b.Parts.Length)return;
        receiving.Remove(k.Parent);
        expected.Remove(k.Parent);
        var text=string.Concat(b.Parts);
        if(Digest(text)!=b.Digest){warn($"Invalid snapshot digest parent={k.Parent}");return;}
        if(live(k.Parent,k.Map) || restore(k.Parent,k.Map,text))reply($"ack|{k}");
    }
}
