using System.Collections.Generic;

namespace THOIFNet;

internal struct SpriteTimeline
{
    private string current;
    private uint revision;
    private float latestTime;
    private Queue<(float Time,string Sprite)>? pending;

    internal void Reset(float birthTime,string sprite)
    {
        pending?.Clear();
        current=sprite;latestTime=birthTime;revision=0;
    }

    internal bool Push(uint version,float time,string sprite,float deathTime)
    {
        if(!Protocol.Newer(version,revision) || time<latestTime || time>=deathTime) return false;
        revision=version;latestTime=time;
        pending ??= new Queue<(float,string)>();
        pending.Enqueue((time,sprite));
        return true;
    }

    internal string Sample(float playback)
    {
        while(pending!=null && pending.Count>0 && pending.Peek().Time<=playback)
            current=pending.Dequeue().Sprite;
        return current;
    }
}
