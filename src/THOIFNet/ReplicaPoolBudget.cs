#nullable enable
using System.Collections.Generic;

namespace THOIFNet;

internal enum ReplicaPoolPriority {Ordinary,Frequent,Critical}

internal sealed class ReplicaPoolBudget<TKey,TReplica> where TKey:notnull
{
    private const int CreationBackpressure=256;
    private const int PriorityAttemptsUnderBackpressure=2;

    private sealed class Bucket
    {
        internal readonly TKey Key;
        internal readonly ReplicaPoolPriority Priority;
        internal readonly LinkedList<(TReplica Replica,int Nodes,long Order)> Items=new();
        internal Bucket(TKey key,ReplicaPoolPriority priority) {Key=key;Priority=priority;}
    }

    private readonly Dictionary<TKey,Bucket> buckets=new();
    private readonly SortedSet<Bucket> oldestBuckets=new(Comparer<Bucket>.Create((left,right)=>
    {
        int priority=left.Priority.CompareTo(right.Priority);
        return priority!=0?priority:left.Items.First!.Value.Order.CompareTo(right.Items.First!.Value.Order);
    }));
    private readonly (int Instances,int Nodes)[] byPriority=new (int,int)[3];
    private readonly Queue<(TReplica Replica,int Nodes)> evicted=new();
    private readonly Stack<LinkedListNode<(TReplica Replica,int Nodes,long Order)>> freeItems=new();
    private readonly int ordinaryLimit,frequentLimit,criticalLimit;
    private long order;
    internal int InstanceLimit {get;}
    internal int NodeLimit {get;}
    internal int DestroyBatch {get;}
    internal int Idle {get;private set;}
    internal int Nodes {get;private set;}
    internal int PeakIdle {get;private set;}
    internal int PeakNodes {get;private set;}
    internal int PeakPerPrefab {get;private set;}
    internal int PeakDeferred {get;private set;}
    internal int DeferredNodes {get;private set;}
    internal int PeakResident {get;private set;}
    internal int PeakResidentNodes {get;private set;}
    internal int Deferred=>evicted.Count;
    internal IEnumerable<TReplica> DeferredReplicas()
    {
        foreach(var item in evicted) yield return item.Replica;
    }
    internal long Evictions {get;private set;}

    internal ReplicaPoolBudget(int instances,int nodes,int ordinary,int frequent,int critical,int destroyBatch)
    {
        InstanceLimit=instances;NodeLimit=nodes;DestroyBatch=destroyBatch;
        ordinaryLimit=ordinary;frequentLimit=frequent;criticalLimit=critical;
    }

    internal int PrefabLimit(ReplicaPoolPriority priority)=>priority switch {
        ReplicaPoolPriority.Critical=>criticalLimit,ReplicaPoolPriority.Frequent=>frequentLimit,_=>ordinaryLimit};

    internal int CreationAttempts(int queued,bool priority)=>Deferred<CreationBackpressure?queued:
        priority?System.Math.Min(queued,PriorityAttemptsUnderBackpressure):0;

    internal bool CanPrebuild(TKey key,int nodes,ReplicaPoolPriority priority)=>
        Idle<InstanceLimit && Nodes+nodes<=NodeLimit &&
        (!buckets.TryGetValue(key,out var bucket) || bucket.Items.Count<PrefabLimit(priority));

    internal int Return(TKey key,TReplica replica,int nodes,ReplicaPoolPriority priority)
    {
        buckets.TryGetValue(key,out var bucket);
        if(nodes>NodeLimit || bucket?.Items.Count==PrefabLimit(priority))
        {Evict(replica,nodes);return 0;}

        if(Idle==InstanceLimit || Nodes+nodes>NodeLimit)
        {
            int eligibleInstances=0,eligibleNodes=0;
            for(var index=0;index<=(int)priority;index++)
            {
                eligibleInstances+=byPriority[index].Instances;
                eligibleNodes+=byPriority[index].Nodes;
            }
            if(Idle-eligibleInstances>=InstanceLimit || Nodes+nodes-eligibleNodes>NodeLimit)
            {Evict(replica,nodes);return 0;}

            while(Idle==InstanceLimit || Nodes+nodes>NodeLimit)
            {
                var oldest=oldestBuckets.Min!;
                var item=oldest.Items.First!;
                var itemNodes=item.Value.Nodes;
                Evict(Remove(oldest,item),itemNodes);
            }
        }

        if(!buckets.TryGetValue(key,out bucket)) buckets.Add(key,bucket=new Bucket(key,priority));
        var slot=freeItems.Count>0?freeItems.Pop():new LinkedListNode<(TReplica,int,long)>(default);
        slot.Value=(replica,nodes,++order);
        bucket.Items.AddLast(slot);
        if(bucket.Items.Count==1) oldestBuckets.Add(bucket);
        ref var totals=ref byPriority[(int)bucket.Priority];
        totals.Instances++;totals.Nodes+=nodes;Nodes+=nodes;Idle++;
        PeakIdle=System.Math.Max(PeakIdle,Idle);
        PeakNodes=System.Math.Max(PeakNodes,Nodes);
        PeakPerPrefab=System.Math.Max(PeakPerPrefab,bucket.Items.Count);
        ObserveResident();
        return bucket.Items.Count;
    }

    internal bool TryTake(TKey key,out TReplica replica)
    {
        if(buckets.TryGetValue(key,out var bucket))
        {
            replica=Remove(bucket,bucket.Items.Last!);
            return true;
        }
        replica=default!;return false;
    }

    private TReplica Remove(Bucket bucket,LinkedListNode<(TReplica Replica,int Nodes,long Order)> item)
    {
        var value=item.Value;
        bool oldest=item==bucket.Items.First;
        if(oldest) oldestBuckets.Remove(bucket);
        bucket.Items.Remove(item);
        item.Value=default;
        freeItems.Push(item);
        if(bucket.Items.Count==0) buckets.Remove(bucket.Key);
        else if(oldest) oldestBuckets.Add(bucket);
        ref var totals=ref byPriority[(int)bucket.Priority];
        totals.Instances--;totals.Nodes-=value.Nodes;Idle--;Nodes-=value.Nodes;
        return value.Replica;
    }

    private void Evict(TReplica replica,int nodes)
    {
        evicted.Enqueue((replica,nodes));Evictions++;DeferredNodes+=nodes;
        PeakDeferred=System.Math.Max(PeakDeferred,evicted.Count);
        ObserveResident();
    }

    private void ObserveResident()
    {
        PeakResident=System.Math.Max(PeakResident,Idle+Deferred);
        PeakResidentNodes=System.Math.Max(PeakResidentNodes,Nodes+DeferredNodes);
    }

    internal int Drain(System.Action<TReplica> destroy,int nodeBudget=int.MaxValue,long deadline=long.MaxValue)
    {
        int count=0,nodes=0;
        while(count<DestroyBatch && evicted.Count!=0)
        {
            // A single oversized hierarchy can still make progress in an otherwise empty batch.
            if(count!=0 && (evicted.Peek().Nodes>nodeBudget-nodes ||
                System.Diagnostics.Stopwatch.GetTimestamp()>=deadline)) break;
            var item=evicted.Dequeue();
            nodes+=item.Nodes;DeferredNodes-=item.Nodes;count++;
            destroy(item.Replica);
        }
        return count;
    }

    internal void RetainIdle(System.Func<TKey,TReplica,bool> retain,System.Action<TReplica> destroy)
    {
        foreach(var key in new List<TKey>(buckets.Keys))
        {
            var bucket=buckets[key];
            for(var item=bucket.Items.First;item!=null;)
            {
                var next=item.Next;
                if(!retain(key,item.Value.Replica)) destroy(Remove(bucket,item));
                item=next;
            }
        }
        while(evicted.Count!=0) destroy(evicted.Dequeue().Replica);
        DeferredNodes=0;
    }

    internal IEnumerable<TReplica> IdleReplicas()
    {
        foreach(var bucket in buckets.Values)
            foreach(var item in bucket.Items) yield return item.Replica;
    }

    internal void Clear()
    {
        buckets.Clear();oldestBuckets.Clear();System.Array.Clear(byPriority,0,byPriority.Length);
        evicted.Clear();freeItems.Clear();Idle=Nodes=DeferredNodes=0;
    }
}

internal static class ReplicaPresentation
{
    internal static bool SpriteReady(bool isSpriteRenderer,bool hasSprite,string appliedSprite,string? targetSprite)=>
        !isSpriteRenderer || hasSprite && (string.IsNullOrEmpty(targetSprite) || appliedSprite==targetSprite);
}

internal struct ReplicaSceneLifetime
{
    internal int EpochGeneration {get;private set;}
    internal int SceneGeneration {get;private set;}

    internal void Reset(bool sameScene)
    {
        EpochGeneration++;
        if(!sameScene) SceneGeneration++;
    }

    internal bool IsCurrent(int generation)=>generation==EpochGeneration;
    internal bool OwnsTemplate(int generation,int templateScene,int activeScene,bool validPrefab)=>
        generation==SceneGeneration && templateScene==activeScene && validPrefab;
}
