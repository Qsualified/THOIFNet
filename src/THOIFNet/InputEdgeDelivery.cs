namespace THOIFNet;

internal enum InputOutcome : byte { Rejected,Applied,Sprint,Fly }

internal enum EdgeDisposition { Ignore, Expired, Cancelled, Deliver }

internal static class InputEdgeDelivery
{
    internal const float ActivationWindow=.180f, HoldTimeout=.300f;
    // Both times are from the same host simulation clock. A healthy incoming
    // stream alone does not tell us whether our movement still reaches it.
    internal static bool CampInputCurrent(uint ack, float stamp, float appliedAt) =>
        ack != 0 && stamp - appliedAt <= 1f;

    internal static EdgeDisposition Classify(uint epoch,uint currentEpoch,uint edge,uint previous,bool redundant,
        bool down,float age,bool superseded)
    {
        if(epoch!=currentEpoch || !Protocol.ShouldApplyEdge(edge,previous,redundant)) return EdgeDisposition.Ignore;
        if(down && age>ActivationWindow) return EdgeDisposition.Expired;
        return superseded ? EdgeDisposition.Cancelled : EdgeDisposition.Deliver;
    }

    internal static ushort Held(ushort held,ushort changed,bool down)=>
        (ushort)(down?held|changed:held&~changed);
}

internal sealed class RemoteInputState
{
    internal readonly InputHolds Holds=new();
    private InputSample sample;
    private bool hasInput;
    private float lastInputTime;
    private ushort expiredActions;
    internal uint Sequence {get;private set;}
    internal bool Expired {get;private set;}
    internal ushort Held=>Expired?(ushort)(Holds.Held&~expiredActions):Holds.Held;

    internal bool TimeoutDue(float now)=>hasInput && (!Expired || expiredActions!=Protocol.ActionMask) &&
        now-lastInputTime>InputEdgeDelivery.HoldTimeout;

    internal void Expire(float now)
    {
        if(!TimeoutDue(now)) return;
        sample=default;
        Holds.LoseStream();
        expiredActions=Protocol.ActionMask;
        Expired=true;
    }

    internal bool ReceiveContinuous(InputSample input,float now,System.ReadOnlySpan<uint> transitions)
    {
        Expire(now);
        if(Expired && Protocol.Newer(Sequence,input.Sequence)) return false;
        var recovering=Expired;
        Expired=false;
        lastInputTime=now;
        Holds.BeginSample(input.Buttons);
        for(var i=0;i<transitions.Length;i++) Holds.Observe(i,transitions[i]);
        return Store(input,recovering);
    }

    internal bool ReceiveEdgeSample(InputSample input,ushort changed,bool down,float age,float now)
    {
        // A delivered press renews its action even while movement and aim are neutral.
        if(down)
        {
            lastInputTime=now;
            expiredActions&=(ushort)~changed;
        }
        if(Expired || !down && age>InputEdgeDelivery.ActivationWindow) return false;
        return Store(input);
    }

    private bool Store(InputSample input,bool recovering=false)
    {
        if(!recovering && hasInput && !Protocol.Newer(input.Sequence,Sequence)) return false;
        sample=input;
        Sequence=input.Sequence;
        hasInput=true;
        return true;
    }

    internal InputSample ForApply(ushort actions)
    {
        var current=Expired?default:sample;
        var buttons=(ushort)((current.Buttons&~Protocol.ActionMask)|actions);
        return new InputSample(current.Sequence,buttons,current.MoveX,current.MoveY,current.DpadX,current.DpadY,
            current.AimX,current.AimY,current.MouseX,current.MouseY);
    }

    internal void ApplyEdge(ushort changed,bool down,ushort previousHeld,ushort appliedButtons,System.Action<InputSample,ushort> apply)
    {
        var held=Held;
        if(down && (appliedButtons&changed)!=0)
            apply(ForApply((ushort)(previousHeld&~changed)),InputHolds.Shoot);
        // Deliver this transition once, then reconcile with the newer sampled hold.
        apply(ForApply(InputEdgeDelivery.Held(held,changed,down)),(ushort)(InputHolds.Shoot|changed));
        if(down && (held&changed)==0) apply(ForApply(held),InputHolds.Shoot);
    }

    internal ActionStatus? BufferedEnd(ushort button,bool blocked,bool pending)
    {
        if(blocked || (expiredActions&button)!=0) return ActionStatus.Cancelled;
        return pending?null:ActionStatus.Rejected;
    }

    internal ActionStatus? ShotEnd(bool blocked)=>blocked || Expired && (expiredActions&InputHolds.Shoot)!=0?ActionStatus.Cancelled:
        (Held&InputHolds.Shoot)==0?ActionStatus.Completed:null;

    internal void Clear()
    {
        hasInput=Expired=false;
        expiredActions=0;
        Sequence=0;
        sample=default;
        Holds.Clear();
    }
}

internal sealed class InputHolds
{
    internal const ushort Shoot=64;
    internal static int Index(ushort bit)=>bit switch {16=>0,32=>1,64=>2,128=>3,256=>4,_=>throw new System.ArgumentOutOfRangeException(nameof(bit))};
    private readonly uint[] consumed=new uint[5], observed=new uint[5];
    private ushort observedBits, consumedBits, suspendedBits, hasConsumed;
    private bool receiving,lostStream,recoverShoot,hasRecoveredShoot;
    private uint recoveredShoot;

    internal void BeginSample(ushort buttons)
    {
        recoverShoot=lostStream && !receiving && (buttons&Shoot)!=0;
        receiving=true;observedBits=(ushort)(buttons&Protocol.ActionMask);
    }

    internal void Observe(int button,uint sequence)
    {
        observed[button]=sequence;
        var bit=(ushort)(16<<button);
        if(bit==Shoot && recoverShoot) {recoveredShoot=sequence;hasRecoveredShoot=true;}
        if((suspendedBits&observedBits&bit)!=0 && sequence==consumed[button]) consumedBits|=bit;
        suspendedBits&=(ushort)~bit;
    }

    internal bool Superseded(ushort bit,uint sequence,bool down)
    {
        var i=Index(bit);
        return (hasConsumed&bit)!=0 && !Protocol.Newer(sequence,consumed[i]) ||
            bit==Shoot && hasRecoveredShoot && !Protocol.Newer(sequence,recoveredShoot) ||
            !down && Protocol.Newer(observed[i],sequence) && (observedBits&bit)!=0;
    }

    internal void Consume(ushort bit,uint sequence,bool held)
    {
        var i=Index(bit);
        if((hasConsumed&bit)!=0 && !Protocol.Newer(sequence,consumed[i])) return;
        hasConsumed|=bit;consumed[i]=sequence;
        consumedBits=InputEdgeDelivery.Held(consumedBits,bit,held);
        suspendedBits&=(ushort)~bit;
    }

    internal ushort Held
    {
        get
        {
            if(!receiving) return consumedBits;
            ushort bits=consumedBits;
            for(var i=0;i<observed.Length;i++)
            {
                var bit=(ushort)(16<<i);
                var recovered=bit==Shoot && hasRecoveredShoot && observed[i]==recoveredShoot && (observedBits&bit)!=0;
                if(Protocol.Newer(observed[i],consumed[i])) bits=InputEdgeDelivery.Held(bits,bit,recovered);
                else if(recovered && observed[i]==consumed[i]) bits|=bit;
            }
            return bits;
        }
    }

    internal void LoseStream()
    {
        if(receiving || !lostStream) suspendedBits=consumedBits;
        receiving=false;recoverShoot=hasRecoveredShoot=false;lostStream=true;consumedBits=0;
    }

    internal void Clear()
    {
        LoseStream();lostStream=false;hasConsumed=0;observedBits=suspendedBits=0;
        System.Array.Clear(consumed,0,consumed.Length);
        System.Array.Clear(observed,0,observed.Length);
    }
}
