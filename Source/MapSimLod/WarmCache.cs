using Verse;
namespace MapSimLod;

// Optional provider. No compile-time dependency and no change to the wire format.
internal static class WarmCache
{
    static readonly System.Runtime.CompilerServices.ConditionalWeakTable<byte[],SnapshotGuard> validated=new();
    static void Check(byte[] raw,int id,int parent)
    {
        // This callback runs on the worker. Only pure, private XML data is accessible.
        var bound=SnapshotGuard.BindParent(raw,parent);
        validated.Add(raw,SnapshotGuard.Read(bound,id));
    }
    internal static SnapshotGuard Guard(byte[] raw,byte[] bound,int id)
    {
        if(validated.TryGetValue(raw,out var result) && result.Id==id){
            validated.Remove(raw);
            return result;
        }
        return SnapshotGuard.Read(bound,id);
    }
    static IDisposable? provider;
    static Func<int,int,string,bool>? offer;
    static Func<int,int,string,byte[]?>? take;
    static Action<int>? forget;
    static readonly Queue<int> recent=new();
    static bool resolved;
    internal static int Hits {get;private set;}
    internal static bool Active=>provider!=null;

    internal static void Reset()
    {
        provider?.Dispose();
        provider=null;resolved=false;offer=null;take=null;forget=null;recent.Clear();Hits=0;
    }
    static void Disable(Exception ex)
    {
        Reset();resolved=true;
        Log.Warning("[MapSimLod] Optional prefetch disabled: "+ex.Message);
    }
    static void Resolve()
    {
        if(resolved)return;
        resolved=true;
        var type=AppDomain.CurrentDomain.GetAssemblies().FirstOrDefault(a=>a.GetName().Name=="RimParallel")?.GetType("RimParallel.Worker");
        if(type==null)return;
        provider=(IDisposable)Activator.CreateInstance(type,new object[]{(Action<byte[],int,int>)Check})!;
        offer=type.GetMethod("Offer")!.CreateDelegate<Func<int,int,string,bool>>(provider);
        take=type.GetMethod("Take")!.CreateDelegate<Func<int,int,string,byte[]?>>(provider);
        forget=type.GetMethod("Forget")!.CreateDelegate<Action<int>>(provider);
    }
    internal static void Prepare(VaultRecord r)
    {
        try{
            Resolve();
            if(offer==null || recent.Contains(r.uniqueId))return;
            if(recent.Count>=2)forget!(recent.Dequeue());
            if(offer(r.uniqueId,r.parentId,r.packed))recent.Enqueue(r.uniqueId);
        }catch(Exception e){Disable(e);}
    }
    internal static void Forget(int id)
    {
        try{
            forget?.Invoke(id);
            int n=recent.Count;
            while(n-->0){int key=recent.Dequeue();if(key!=id)recent.Enqueue(key);}
        }catch(Exception e){Disable(e);}
    }
    internal static byte[]? Consume(VaultRecord r)
    {
        try{
            var raw=take?.Invoke(r.uniqueId,r.parentId,r.packed);
            Forget(r.uniqueId);
            if(raw!=null)Hits++;
            return raw;
        }catch(Exception e){Disable(e);return null;}
    }
}
