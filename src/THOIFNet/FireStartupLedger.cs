using System;

namespace THOIFNet;

internal enum FireStartupState : byte { Pending, Confirmed, Rejected, Expired, Cancelled, LocalTimedOut }

internal sealed class FireStartupLedger
{
    internal const int PendingCapacity=16;
    internal const int Capacity=128;
    internal const double Timeout=.45;
    internal const double DedupeWindow=3;

    internal struct Entry
    {
        internal uint Edge;
        internal double Sampled,Deadline,FeedbackMs;
        internal FireStartupState State;
        internal bool Enabled,Preview,Presented,AuthorityObserved;
    }

    private readonly Entry[] entries=new Entry[Capacity];
    internal int Pending {get;private set;}

    internal int Find(uint edge)
    {
        for(var i=0;i<entries.Length;i++)
            if(entries[i].Edge==edge) return i;
        return -1;
    }

    internal ref Entry At(int index)=>ref entries[index];

    internal bool Begin(uint edge,double now,bool enabled,bool eligible=true)
    {
        if(edge==0 || Pending==PendingCapacity || Find(edge)>=0) return false;
        int index=Array.FindIndex(entries,entry=>entry.Edge==0);
        if(index<0) return false;
        entries[index]=new Entry {
            Edge=edge,Sampled=now,Deadline=now+Timeout,Enabled=enabled,Preview=enabled && eligible,FeedbackMs=-1
        };
        Pending++;
        return true;
    }

    internal bool CanPresent(int index)
    {
        ref var entry=ref entries[index];
        return entry.State==FireStartupState.Confirmed || entry.State==FireStartupState.Pending && entry.Preview;
    }

    // Both the predicted and authoritative paths claim the same one-shot presentation.
    internal bool Present(int index,double now)
    {
        ref var entry=ref entries[index];
        if(entry.Presented || !CanPresent(index)) return false;
        entry.Presented=true;
        entry.FeedbackMs=(now-entry.Sampled)*1000;
        return true;
    }

    internal bool Resolve(int index,ActionResult result,double now)
    {
        ref var entry=ref entries[index];
        if(entry.Edge!=result.Edge || result.Button!=InputHolds.Shoot || result.Version!=1 ||
            entry.State!=FireStartupState.Pending) return false;
        var state=result.Status switch
        {
            ActionStatus.Accepted when result.Mode==ActionMode.DefaultShoot=>FireStartupState.Confirmed,
            ActionStatus.Accepted=>FireStartupState.Cancelled,
            ActionStatus.Rejected=>FireStartupState.Rejected,
            ActionStatus.Expired=>FireStartupState.Expired,
            ActionStatus.Cancelled=>FireStartupState.Cancelled,
            _=>FireStartupState.Pending
        };
        if(state==FireStartupState.Pending) return false;
        End(index,state,now);
        return true;
    }

    internal void Tick(double now,bool cancel,Action<int> ended)
    {
        for(var i=0;i<entries.Length;i++)
        {
            ref var entry=ref entries[i];
            if(entry.Edge==0) continue;
            if(entry.State==FireStartupState.Pending)
            {
                if(!cancel && now<entry.Deadline) continue;
                End(i,cancel?FireStartupState.Cancelled:FireStartupState.LocalTimedOut,now);
                ended(i);
            }
            else if(now>=entry.Deadline) entry=default;
        }
    }

    private void End(int index,FireStartupState state,double now)
    {
        ref var entry=ref entries[index];
        entry.State=state;
        entry.Deadline=now+DedupeWindow;
        Pending--;
    }

    internal void Clear()
    {
        Array.Clear(entries,0,entries.Length);
        Pending=0;
    }
}
