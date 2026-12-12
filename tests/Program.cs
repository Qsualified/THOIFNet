using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using System.Threading.Tasks;
using LiteNetLib;
using LiteNetLib.Utils;
using THOIFNet;

var assertions=0;
void Check(bool condition,string name) { if(!condition) throw new Exception("FAIL: "+name); assertions++; }
void Reject(Action action,string name)
{
    try {action();}
    catch(InvalidDataException) {assertions++;return;}
    throw new Exception("FAIL: "+name+" was accepted");
}
if(args is ["--pair-startup-fixtures",var fixtureDirectory])
{
    PairStoreChecks.CreateStartupFixtures(fixtureDirectory);
    return;
}
if(args is not ["--protocol-only"]) PairStoreChecks.Run(Check);
{
    var write=new TaskCompletionSource<bool>();
    var completed=false;
    var released=false;
    Exception failure=null;
    System.Collections.IEnumerator FinishPairWrite()
    {
        try
        {
            foreach(var frame in TransitionCoroutine.WaitFor(write.Task)) yield return frame;
            completed=true;
        }
        finally {released=true;}
    }
    using(var transition=TransitionCoroutine.Run(FinishPairWrite(),ex=>failure=ex).GetEnumerator())
    {
        Check(transition.MoveNext() && transition.Current==null && !completed,
            "A14 an unfinished pair write gives control back to the frame");
        Check(transition.MoveNext() && !completed && !released,
            "A14 continued polling cannot complete the transition ahead of the write");
        write.SetResult(true);
        Check(!transition.MoveNext() && completed && released && failure==null,
            "A14 successful durability allows transition completion");
    }
    var writeError=new IOException("pair write failed");
    write=new TaskCompletionSource<bool>();
    completed=released=false;
    using(var transition=TransitionCoroutine.Run(FinishPairWrite(),ex=>failure=ex).GetEnumerator())
    {
        Check(transition.MoveNext(),"A14 a delayed fault can arrive while the transition is waiting");
        write.SetException(writeError);
        Check(!transition.MoveNext() && !completed && released && failure==writeError,
            "A14 the guarded transition observes a failed write and releases the iterator");
    }
    write=new TaskCompletionSource<bool>();
    completed=released=false;
    using(var transition=TransitionCoroutine.Run(FinishPairWrite(),ex=>failure=ex).GetEnumerator())
    {
        write.SetCanceled();
        Check(!transition.MoveNext() && !completed && released && failure is OperationCanceledException,
            "A14 canceled writes cannot complete the transition");
    }
}
{
    var queue=new PerformanceReportQueue();
    using var release=new ManualResetEventSlim();
    var failure=new IOException("report write failed");
    var firstFinished=false;
    var secondSawFirst=false;
    queue.Enqueue("first.json",false,()=>{
        release.Wait();
        firstFinished=true;
        throw failure;
    });
    queue.Enqueue("second.json",true,()=>secondSawFirst=firstFinished);
    Check(!queue.TryTakeCompleted(out _),"A13 report publication does not wait for an unfinished write");
    release.Set();
    Check(queue.Wait(5000),"A13 completed first report available at shutdown");
    Check(queue.TryTakeCompleted(out var first) && first.Path=="first.json" && !first.Manual &&
        first.Work.Exception?.InnerException==failure,"A13 the failed write is published with its error");
    Check(queue.Wait(5000) && secondSawFirst,"A13 second report finishes after a failure in the same budget");
    Check(queue.TryTakeCompleted(out var second) && second.Path=="second.json" && second.Manual &&
        second.Work.IsCompletedSuccessfully && !queue.TryTakeCompleted(out _),"A13 the successful write is published once");
    var stalled=new PerformanceReportQueue();
    release.Reset();
    stalled.Enqueue("stalled.json",true,()=>release.Wait());
    Check(!stalled.Wait(250) && !stalled.TryTakeCompleted(out _) && stalled.Unfinished().Single()=="stalled.json",
        "A13 timed out report is never published as saved");
    var secondExit=Stopwatch.StartNew();
    Check(!stalled.Wait(250) && secondExit.ElapsedMilliseconds<100,"A13 destroy reuses the expired quit deadline");
    release.Set();
    Check(SpinWait.SpinUntil(()=>stalled.TryTakeCompleted(out _),5000) && !stalled.TryTakeCompleted(out _),
        "A13 late completion is taken only once");
}
{
    var failure=new InvalidOperationException("camp load failed");
    var next=Task.FromResult(1);
    var failed=HeroCampWork.Append(Task.FromException(failure),next);
    Check(failed.IsFaulted && failed.Exception!.InnerException==failure,"F01 subsequent success preserves a camp failure");
    var canceled=HeroCampWork.Append(Task.FromCanceled(new CancellationToken(true)),next);
    Check(canceled.IsCanceled,"F01 subsequent success preserves camp cancellation");
    Check(HeroCampWork.Append(Task.CompletedTask,next)==next && next.IsCompletedSuccessfully,
        "F01 successful camp work is replaced without accumulating tasks");
}
{
    var pool=new ReplicaPoolBudget<string,string>(4,9,2,3,2,2);
    var ordinary=ReplicaPoolPriority.Ordinary;
    var frequent=ReplicaPoolPriority.Frequent;
    var critical=ReplicaPoolPriority.Critical;
    Check(pool.Return("dust","old dust",2,ordinary)==1 && pool.Return("dust","new dust",2,ordinary)==2,
        "pool accepts up to each prefab high water");
    Check(pool.Return("dust","extra dust",2,ordinary)==0 && pool.Idle==2 && pool.Deferred==1,
        "prefab high water rejects the excess without increasing idle residency");
    pool.Return("other","other dust",2,ordinary);
    pool.Return("player","player",2,critical);
    Check(pool.Idle==4 && pool.Nodes==8 && pool.PeakIdle==4,"global instance high water");
    pool.Return("frequent","frequent",3,frequent);
    Check(pool.Idle==4 && pool.Nodes==9 && pool.PeakNodes==9,"global node high water");
    Check(pool.IdleReplicas().Contains("player") && pool.IdleReplicas().Contains("frequent") &&
        !pool.IdleReplicas().Contains("old dust") && pool.IdleReplicas().Contains("new dust"),
        "global pressure evicts the oldest low-frequency instance first");
    Check(pool.Return("large","oversized ordinary",6,ordinary)==0 && pool.Idle==4 && pool.Nodes==9 &&
        pool.IdleReplicas().Contains("other dust"),"ordinary cannot displace frequent or critical or evict items if it still cannot fit");
    pool.Return("boss","boss",4,critical);
    Check(pool.Idle==3 && pool.Nodes==9 && pool.IdleReplicas().Order().SequenceEqual(new[]{"boss","frequent","player"}),
        "node budget evicts multiple lower-priority prefabs for a critical instance");
    Check(!pool.CanPrebuild("frequent",1,frequent) && pool.Evictions==5,"warm admission cannot evict an idle replica");
    var destroyed=new List<string>();
    Check(pool.Drain(destroyed.Add)==2 && pool.Deferred==3 && pool.DeferredNodes==10 &&
        destroyed.SequenceEqual(new[]{"extra dust","old dust"}),"first destruction batch is bounded and FIFO");
    Check(pool.Drain(destroyed.Add)==2 && pool.Deferred==1 &&
        destroyed.Skip(2).SequenceEqual(new[]{"oversized ordinary","new dust"}),"second destruction batch preserves eviction order");
    Check(pool.Drain(destroyed.Add)==1 && pool.Drain(destroyed.Add)==0 && pool.DeferredNodes==0 &&
        destroyed.Last()=="other dust","last destruction batch drains exactly the remainder");
    Check(pool.TryTake("frequent",out var replica) && replica=="frequent" && pool.Nodes==6 &&
        pool.CanPrebuild("frequent",3,frequent),"taking an idle replica restores both budget dimensions");
    Check(pool.PeakResident==8 && pool.PeakResidentNodes==23,"resident peak includes deferred destruction");
    pool.Clear();
    Check(pool.Idle==0 && pool.Nodes==0 && pool.Deferred==0 && !pool.TryTake("boss",out _),"epoch clear empties all idle and deferred instances");

    pool.Return("bullet","safe",2,ordinary);
    pool.Return("bullet","also safe",2,ordinary);
    pool.Return("bullet","deferred",2,ordinary);
    pool.Return("player","bound player",3,critical);
    destroyed.Clear();
    pool.RetainIdle((key,_)=>key=="bullet",destroyed.Add);
    Check(pool.Idle==2 && pool.Nodes==4 && pool.Deferred==0 && pool.DeferredNodes==0 &&
        destroyed.SequenceEqual(new[]{"bound player","deferred"}),"retry retains only resettable idle instances");
    Check(pool.TryTake("bullet",out var retry) && retry=="also safe" && pool.Nodes==2,
        "retry retention preserves bucket order and charges retained nodes");

    var indexed=new ReplicaPoolBudget<string,string>(3,20,3,3,3,3);
    indexed.Return("a","a1",1,ordinary);
    indexed.Return("b","b1",1,ordinary);
    indexed.Return("a","a2",1,ordinary);
    indexed.Return("c","c1",1,frequent);
    indexed.Return("d","d1",1,frequent);
    Check(indexed.DeferredReplicas().SequenceEqual(new[]{"a1","b1"}),
        "B07 advancing a bucket head reorders it against other buckets of the same priority");
    indexed.RetainIdle((_,value)=>value!="a2",_=>{});
    indexed.Return("e","e1",1,ordinary);
    indexed.Return("f","f1",20,ordinary);
    Check(indexed.DeferredReplicas().SequenceEqual(new[]{"f1"}) && indexed.IdleReplicas().Contains("e1"),
        "B07 retention updates eligibility and rejects an incoming replica without partial eviction");

    var burst=new ReplicaPoolBudget<string,int>(432,1536,64,128,16,24);
    for(int i=0;i<344;i++) burst.Return("bullet",i,1,ordinary);
    var retiredBullets=new List<int>();
    Check(burst.Deferred==280 && burst.Drain(retiredBullets.Add)==24 && burst.Deferred==256,
        "same-frame bullet retirements leave a 256-item backlog after bounded destruction");
    Check(burst.CreationAttempts(10,priority:false)==0,"ordinary creation pauses at the 256-item backlog threshold");
    var priority=new Queue<string>(new[]{"Boss","Player","Critical visual"});
    var attempted=new List<string>();
    for(int remaining=burst.CreationAttempts(priority.Count,priority:true);remaining>0;remaining--)
        attempted.Add(priority.Dequeue());
    Check(attempted.SequenceEqual(new[]{"Boss","Player"}) && priority.Peek()=="Critical visual",
        "Boss and Player get creation attempts in the same frame with a two-attempt pressure budget");
    Check(burst.Drain(retiredBullets.Add)==24 && retiredBullets.Count==48 && burst.Deferred==232 &&
        burst.CreationAttempts(10,priority:false)==10 && burst.CreationAttempts(3,priority:true)==3,
        "the second destruction batch remains bounded and both queues regain their normal allowance");

    var destruction=new ReplicaPoolBudget<string,int>(1,10,1,1,1,24);
    destruction.Return("idle",0,1,ordinary);
    destruction.Return("idle",1,9,ordinary);
    destruction.Return("idle",2,2,ordinary);
    destruction.Return("idle",3,2,ordinary);
    var finished=new List<int>();
    Check(destruction.Drain(finished.Add,nodeBudget:4)==1 && finished.SequenceEqual(new[]{1}),
        "destruction budget allows one oversized hierarchy to make progress");
    Check(destruction.Drain(finished.Add,nodeBudget:4,deadline:0)==1 && destruction.DeferredNodes==2,
        "expired frame budget stops after the first hierarchy");
    Check(destruction.Drain(finished.Add,nodeBudget:4)==1 && finished.SequenceEqual(new[]{1,2,3}),
        "deferred destruction preserves order across node and time budgets");

    var life=new ReplicaSceneLifetime();
    var sceneGeneration=life.SceneGeneration;
    var oldEpoch=life.EpochGeneration;
    Check(life.IsCurrent(oldEpoch) && life.OwnsTemplate(sceneGeneration,17,17,true),"live template and callback belong to their scope");
    life.Reset(sameScene:true);
    Check(!life.IsCurrent(oldEpoch) && life.IsCurrent(life.EpochGeneration) &&
        life.OwnsTemplate(sceneGeneration,17,17,true),"same-scene retry invalidates callbacks but retains a valid template");
    Check(!life.OwnsTemplate(sceneGeneration,17,18,true) && !life.OwnsTemplate(sceneGeneration,17,17,false),
        "same-scene flag cannot retain a foreign or invalid prefab");
    oldEpoch=life.EpochGeneration;
    life.Reset(sameScene:false);
    Check(!life.IsCurrent(oldEpoch) && !life.OwnsTemplate(sceneGeneration,17,17,true),
        "scene change or leave invalidates templates and callbacks even if Unity reuses the scene handle");
}
Check(!ReplicaPresentation.SpriteReady(true,true,"","Target"),"unapplied template sprite does not count as first visible");
Check(!ReplicaPresentation.SpriteReady(true,true,"Previous","Target"),"an old sprite does not count while its replacement is pending");
Check(!ReplicaPresentation.SpriteReady(true,false,"Target","Target"),"a matching name without a live sprite does not count");
Check(ReplicaPresentation.SpriteReady(true,true,"Target","Target"),"the applied target sprite counts as first visible");
Check(ReplicaPresentation.SpriteReady(true,true,"Previous","") && !ReplicaPresentation.SpriteReady(true,false,"",""),
    "sprite renderers without a target name retain the actual sprite requirement");
Check(ReplicaPresentation.SpriteReady(false,false,"","") && ReplicaPresentation.SpriteReady(false,false,"",null),
    "Spine and particle renderers retain visibility without a sprite asset or target name");
var isolatedRevision=Directory.CreateTempSubdirectory("thoif-revision-");
try
{
    var a=Guid.NewGuid().ToString("N");var b=Guid.NewGuid().ToString("N");var run=Guid.NewGuid().ToString("N");
    var durableStore=new HeroPairStore(isolatedRevision.FullName,a,b,background:true);
    durableStore.Begin(run,a,new[]{new HeroMeta(),new HeroMeta()});
    durableStore.PendingWrite.GetAwaiter().GetResult();
    Check(durableStore.DurableRevision==1 && new HeroPairStore(isolatedRevision.FullName,b,a).DurableRevision==1,"new and reloaded revisions reflect disk");
    var reloaded=new HeroPairStore(isolatedRevision.FullName,b,a);
    var cleanCoins=reloaded.Current!.Players[0].Coins;
    reloaded.Current.Players[0].Coins++;
    reloaded.Current.Camp.Performances.Add("runtime","edited");
    var reopened=new HeroPairStore(isolatedRevision.FullName,a,b);
    Check(reopened.Current!.Players[0].Coins==cleanCoins && reopened.Current.Camp.Performances.Count==0,
        "A18 cached history keeps runtime changes out of subsequent reads");
    var part=Directory.GetFiles(reloaded.PartsPath).Single();
    var originalPart=File.ReadAllText(part);
    File.WriteAllText(part,originalPart+"corrupt");
    try
    {
        Reject(()=>new HeroPairStore(isolatedRevision.FullName,b,a),"A18 cached history checks the segment on disk again");
    }
    finally {File.WriteAllText(part,originalPart);}
    var cachePaths=Enumerable.Range(0,7).Select(i=>Directory.CreateDirectory(Path.Combine(isolatedRevision.FullName,"cache-"+i)).FullName).ToArray();
    var cacheName=Path.GetFileName(reopened.FilePath);
    for(int i=0;i<5;i++) File.WriteAllLines(Path.Combine(cachePaths[i],cacheName),new[]{reopened.Head,reopened.Lines[0]});
    var cachedStores=cachePaths.Take(4).Select(path=>new HeroPairStore(path,a,b)).ToArray();
    _=new HeroPairStore(cachePaths[0],a,b);
    _=new HeroPairStore(cachePaths[4],a,b);
    Check(ReferenceEquals(cachedStores[0].Lines[0],new HeroPairStore(cachePaths[0],a,b).Lines[0]) &&
        !ReferenceEquals(cachedStores[1].Lines[0],new HeroPairStore(cachePaths[1],a,b).Lines[0]),
        "A18 history entry limit evicts the least recently loaded pair");
    var paddedPayload=reopened.Lines[0].Substring(65)+new string(' ',600000);
    var paddedHead=Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(paddedPayload))).ToLowerInvariant();
    var paddedLine=paddedHead+" "+paddedPayload;
    foreach(var path in cachePaths.Skip(5)) File.WriteAllLines(Path.Combine(path,cacheName),new[]{paddedHead,paddedLine});
    var largeHistory=new HeroPairStore(cachePaths[5],a,b);
    _=new HeroPairStore(cachePaths[6],a,b);
    Check(!ReferenceEquals(largeHistory.Lines[0],new HeroPairStore(cachePaths[5],a,b).Lines[0]),
        "A18 total text budget evicts a history even below the entry limit");
    File.WriteAllLines(Path.Combine(cachePaths[6],cacheName),new[]{paddedHead,paddedLine+"corrupt"});
    Reject(()=>new HeroPairStore(cachePaths[6],a,b),"A18 evicted histories still verify every line digest");
    using var held=new FileStream(durableStore.FilePath+".lock",FileMode.Open,FileAccess.ReadWrite,FileShare.None);
    durableStore.Finish(run);
    bool failed=false;
    try {durableStore.PendingWrite.GetAwaiter().GetResult();}
    catch(IOException) {failed=true;}
    Check(failed && durableStore.Lines.Count==2 && durableStore.DurableRevision==1 &&
        Protocol.WaitForRevision(Message.HeroTerminal,2,durableStore.DurableRevision,false) &&
        !Protocol.WaitForRevision(Message.Pause,2,durableStore.DurableRevision,true),"failed commit cannot release settlement or hold a pause");
}
finally {isolatedRevision.Delete(recursive:true);}
var sample=new InputSample(uint.MaxValue,1023,-32767,32767,0,16384,-100,100,-12.5f,4);
var writer=new NetDataWriter();
Protocol.WriteInput(writer,sample);
Check(writer.Length==Protocol.InputSize,"wire size");
var bytes=writer.CopyData();
var roundTrip=Protocol.ReadInput(new NetDataReader(bytes));
Check(roundTrip.Sequence==sample.Sequence && roundTrip.Buttons==sample.Buttons && roundTrip.MouseX==-12.5f && roundTrip.MoveX==-32767,"round trip");
for(var length=0;length<bytes.Length;length++)
{
    var truncated=new byte[length];Array.Copy(bytes,truncated,length);
    Reject(()=>Protocol.ReadInput(new NetDataReader(truncated)),"truncated input "+length);
}
writer.Reset();Protocol.WriteInput(writer,new InputSample(1,ushort.MaxValue,0,0,0,0,0,0,0,0));
Reject(()=>Protocol.ReadInput(new NetDataReader(writer.CopyData())),"unknown buttons");
writer.Reset();Protocol.WriteInput(writer,new InputSample(1,0,short.MinValue,0,0,0,0,0,0,0));
Reject(()=>Protocol.ReadInput(new NetDataReader(writer.CopyData())),"invalid axis");
writer.Reset();Protocol.WriteInput(writer,new InputSample(1,0,0,0,0,0,0,0,float.NaN,0));
Reject(()=>Protocol.ReadInput(new NetDataReader(writer.CopyData())),"invalid mouse coordinate");
Check(Protocol.Newer(0,uint.MaxValue),"sequence rollover");
Check(!Protocol.Newer(10,10) && !Protocol.Newer(9,10),"duplicate and stale sequence");
Check(Protocol.Axis(-2)==-32767 && Protocol.Axis(2)==32767,"axis clamping");
writer.Reset();writer.Put("琪露诺 / UDP");
Check(Protocol.ReadString(new NetDataReader(writer.CopyData()),32)=="琪露诺 / UDP","UTF8");
writer.Reset();writer.Put((ushort)60000);
Reject(()=>Protocol.ReadString(new NetDataReader(writer.CopyData()),128),"oversized string");
writer.Reset();writer.Put("abc");
var malformed=writer.CopyData();Array.Resize(ref malformed,malformed.Length-1);
Reject(()=>Protocol.ReadString(new NetDataReader(malformed),32),"truncated string");

Check(Protocol.Version==29,"protocol version 29");
Check(Protocol.ValidDelivery(Message.Practice,Protocol.ControlChannel,DeliveryMethod.ReliableOrdered) &&
    !Protocol.ValidDelivery(Message.Practice,Protocol.ControlChannel,DeliveryMethod.Unreliable),"practice uses ordered control");
foreach(byte hp in new byte[]{1,10,11,50})
    Check(Protocol.ReadBossHp(new NetDataReader(new[]{hp}))==hp,"valid room Boss HP "+hp);
foreach(var badHp in new[]{Array.Empty<byte>(),new byte[]{0},new byte[]{51},new byte[]{10,1}})
    Reject(()=>Protocol.ReadBossHp(new NetDataReader(badHp)),"invalid room Boss HP or trailing bytes");
Check((byte)Message.HeroViewDelta==64 && Protocol.CarriesRevision(Message.HeroViewDelta) &&
    Protocol.ValidDelivery(Message.HeroViewDelta,Protocol.ControlChannel,DeliveryMethod.ReliableOrdered),"dialogue delta uses a new ordered message");
writer.Reset();writer.Put(8u);writer.Put(7u);
Check(Protocol.ReadViewRevision(new NetDataReader(writer.CopyData()))==(8u,7u),"dialogue revision round trip");
Check(!Protocol.AcceptViewRevision(6,8,7) && !Protocol.AcceptViewRevision(8,7,6),"dialogue discards gapped and old deltas");
Check(Protocol.AcceptViewRevision(6,9,0) && Protocol.AcceptViewRevision(9,10,9) &&
    !Protocol.AcceptViewRevision(0,10,9),"dialogue baseline restores deltas after loss and reconnect");
Check(Protocol.ReliableChannel(Message.HeroToBoss)==Protocol.ControlChannel &&
    Protocol.ReliableChannel(Message.BossToHero)==Protocol.ControlChannel &&
    !Protocol.LatestOnly(Message.HeroToBoss) && !Protocol.LatestOnly(Message.BossToHero),
    "expedition switches share the ordered control channel");
Check(Protocol.CarriesRevision(Message.HeroToBoss),"expedition entry waits for its durable camp record");
{
    var profile=new MotionProfile {Version=1,Step=.02f,Gravity=-10,Damping=2,JumpSpeed=10,
        ReleasedGravity=3,FallGravity=2,MaxJumpHold=.10f,FallSpeedLimit=99,
        FlySpeed=10,FlyAcceleration=5,FloorY=0,MinX=-2,MaxX=2,CharacterWidth=.5f};
    var ground=new MotionState {Epoch=2,Tick=10,Grounded=true,Mode=MotionMode.Ground,Version=1};
    MotionInput Input(int tick,bool held=false,bool press=false,bool sprint=false,int x=0,int y=0,ushort version=1,uint epoch=2)=>
        new MotionInput(epoch,tick,version,new InputSample((uint)(tick+100),
            (ushort)((held?16:0)|(sprint?32:0)),0,0,0,0,0,0,0,0),x,y,held,press);
    bool Close(float actual,float expected)=>MathF.Abs(actual-expected)<1e-5f;
    var shadow=new MotionShadow(profile);
    Check(shadow.Synchronize(ground) && shadow.Advance(Input(11,held:true,press:true)) &&
        shadow.Current is MotionState jump && jump.Mode==MotionMode.Rise && !jump.Grounded &&
        Close(jump.Vy,9.8f/1.04f) && Close(jump.Y,jump.Vy*.02f),"shadow ordinary jump uses fixed-step gravity and damping");
    var heldVelocity=shadow.Current!.Value.Vy;
    Check(shadow.Advance(Input(12)) && Close(shadow.Current!.Value.Vy,(heldVelocity-.8f)/1.04f),
        "shadow early release adds gravity before integration");
    Check(shadow.Replay(ground,12,out var replayed) && replayed.Y==shadow.Current!.Value.Y &&
        replayed.Tick==12,"shadow replay is deterministic for the complete fixed-step inputs");
    Check(!shadow.Replay(ground,13,out _),"shadow replay cannot claim a future completed tick");

    var crest=ground;crest.Mode=MotionMode.Fall;crest.Grounded=false;crest.Y=.035f;crest.Vy=-1;
    Check(shadow.Synchronize(crest) && shadow.Advance(Input(11)) &&
        Close(shadow.Current!.Value.Vy,-1.6f/1.04f),"shadow falling adds gravity before integration");
    Check(shadow.Advance(Input(12)) && shadow.Current is MotionState landed &&
        landed.Mode==MotionMode.Ground && landed.Grounded && landed.Y==profile.FloorY && landed.Vy==0,
        "shadow landing stops on the static floor");
    var flight=ground;flight.Mode=MotionMode.Fly;flight.Grounded=false;flight.Y=1;
    Check(shadow.Synchronize(flight) && shadow.Advance(Input(11,sprint:true)) &&
        shadow.Current!.Value.Y==1 && shadow.Current!.Value.X==0,"shadow native flight hold can hover");
    for(int tick=12;tick<=21;tick++)
        Check(shadow.Advance(Input(tick,sprint:true,x:1,y:1)),"shadow bounded static flight step "+tick);
    var diagonal=shadow.Current!.Value;
    Check(Close(diagonal.X,diagonal.Y-1) && diagonal.X>0 && diagonal.FlyX==1,
        "shadow diagonal flight accelerates and normalizes both axes");
    Check(shadow.Advance(Input(22,sprint:true)) && shadow.Current!.Value.X==diagonal.X &&
        shadow.Current!.Value.Y==diagonal.Y,"released flight directions return to hover");
    flight.X=profile.MaxX;
    Check(shadow.Synchronize(flight) && !shadow.Advance(Input(11,sprint:true,x:1)) &&
        shadow.FallbackCount(MotionFallback.UnknownContact)==1,"shadow stops before leaving known static terrain");

    var history=new InputHistory();
    for(int i=0;i<InputHistory.Capacity;i++)
        Check(history.Append(Input(10+i)),"shadow fixed history accepts available slot "+i);
    Check(!history.Append(Input(10+InputHistory.Capacity)) &&
        history.TryRead(10,out var old) && old.Effective.Sequence==110 && old.Version==1,
        "shadow history does not overwrite unacknowledged input or parameter version");
    history.DiscardThrough(12);
    Check(!history.TryRead(12,out _) && history.TryRead(13,out _) &&
        history.Append(Input(10+InputHistory.Capacity)),"shadow fixed history truncates only covered steps");
    Check(!history.Append(Input(11+InputHistory.Capacity,epoch:3)),"shadow fixed history cannot cross epochs");
    var bounded=new MotionShadow(profile);
    Check(bounded.Synchronize(ground),"shadow starts from valid authority");
    for(int i=1;i<=InputHistory.Capacity;i++)
        Check(bounded.Advance(Input(10+i)),"shadow accepts bounded prediction input "+i);
    Check(!bounded.Advance(Input(11+InputHistory.Capacity)) && bounded.Current==null &&
        bounded.FallbackCount(MotionFallback.HistoryOverflow)==1,"shadow history overflow suspends prediction");
    Check(!bounded.Synchronize(ground),"shadow waits for an authority newer than the overflow");
    var afterOverflow=ground;afterOverflow.Tick=12+InputHistory.Capacity;
    Check(bounded.Synchronize(afterOverflow),"shadow resynchronizes from later authority");
    for(int i=1;i<=MotionShadow.MaxReplaySteps+1;i++)
        Check(bounded.Advance(Input(afterOverflow.Tick+i)),"shadow replay setup "+i);
    Check(bounded.Replay(afterOverflow,afterOverflow.Tick+MotionShadow.MaxReplaySteps,out _) &&
        !bounded.Replay(afterOverflow,afterOverflow.Tick+MotionShadow.MaxReplaySteps+1,out _) &&
        bounded.FallbackCount(MotionFallback.ReplayLimit)==1 && bounded.Current==null,
        "shadow enforces the replay step budget");
    var missing=new MotionShadow(profile);
    Check(missing.Synchronize(ground) && missing.Advance(Input(11)) && missing.Advance(Input(12)),
        "shadow replay coverage setup");
    missing.CoverThrough(11);
    Check(!missing.Replay(ground,12,out _) && missing.FallbackCount(MotionFallback.HistoryOverflow)==1,
        "shadow replay rejects a history gap");

    foreach(var reason in new[]{MotionFallback.SprintToFly,MotionFallback.Knockback,MotionFallback.Death,
        MotionFallback.ParameterChange,MotionFallback.BossDisplacement,MotionFallback.DynamicContact,
        MotionFallback.UnknownContact,MotionFallback.PauseOrScene})
    {
        var guarded=new MotionShadow(profile);
        Check(guarded.Synchronize(ground) && !guarded.Advance(Input(11),reason) &&
            !guarded.Advance(Input(12),reason) && !guarded.Advance(Input(13)) &&
            guarded.FallbackCount(reason)==1 && !guarded.Synchronize(ground),"shadow suspends and counts "+reason);
        var fresh=ground;fresh.Tick=12;
        Check(!guarded.Synchronize(fresh),"shadow rejects same-tick recovery after "+reason);
        fresh.Epoch=1;fresh.Tick=99;
        Check(!guarded.Synchronize(fresh),"shadow rejects an older epoch after "+reason);
        fresh.Epoch=2;fresh.Tick=14;
        Check(guarded.Synchronize(fresh) && guarded.Advance(Input(15)),"shadow resumes from fresh authority after "+reason);
    }
    var parameters=new MotionShadow(profile);
    Check(parameters.Synchronize(ground) && !parameters.Advance(Input(11,version:2)) &&
        parameters.FallbackCount(MotionFallback.ParameterChange)==1,"shadow detects input parameter version changes");
    var badVersion=ground;badVersion.Tick=12;badVersion.Version=2;
    Check(!parameters.Synchronize(badVersion),"shadow cannot resume under unsupported parameters");
    var sprint=new MotionShadow(profile);
    Check(sprint.Synchronize(crest) && !sprint.Advance(Input(11,sprint:true)) &&
        sprint.FallbackCount(MotionFallback.SprintToFly)==1,"shadow does not infer an airborne sprint-to-flight transition");
    var floatFall=new MotionShadow(profile);
    Check(floatFall.Synchronize(crest) && !floatFall.Advance(Input(11,held:true)) &&
        floatFall.FallbackCount(MotionFallback.UnsupportedMotion)==1,"shadow excludes held-jump float forces from stationary fall");

    var actual=ground;var predicted=actual;predicted.X=.3f;predicted.Y=.4f;
    Check(MotionShadow.SameTickError(predicted,actual,.5f,out var units,out var widths) &&
        Close(units,.5f) && Close(widths,1),"shadow same-tick Euclidean error in world units and character widths");
    Check(!MotionShadow.SameTickError(predicted,actual,0,out _,out _) &&
        !MotionShadow.SameTickError(predicted,actual,float.NaN,out _,out _),"shadow rejects an invalid character width");
    predicted.Tick++;
    Check(!MotionShadow.SameTickError(predicted,actual,.5f,out _,out _),"shadow cannot compare different ticks");
    predicted.Tick=actual.Tick;predicted.Epoch--;
    Check(!MotionShadow.SameTickError(predicted,actual,.5f,out _,out _),"shadow cannot compare different epochs");
    var distribution=MotionShadow.Summarize(Enumerable.Range(1,100).Reverse().Select(i=>(float)i).ToArray());
    Check(distribution.Samples==100 && distribution.P50==50 && distribution.P95==95 &&
        distribution.P99==99 && distribution.Max==100,"shadow distribution uses nearest-rank percentiles");
    var empty=MotionShadow.Summarize(Array.Empty<float>());
    Check(empty.Samples==0 && empty.P95==null && empty.Max==null,"shadow empty statistics stay unavailable");
    var one=MotionShadow.Summarize(new[]{.25f});
    Check(one.P50==.25f && one.P95==.25f && one.P99==.25f && one.Max==.25f,"shadow single-sample distribution");
}
var poseHistory=new PoseHistory<int>();
Check(!poseHistory.Observe(1,2).Ready && poseHistory.Observe(1,2).Underflow,"empty pose history underflow");
poseHistory.Store(1,1);
Check(poseHistory.Observe(.99f,1).BeforeOldest && !poseHistory.Observe(1,1).BeforeOldest &&
    poseHistory.Observe(1.05f,1.06f).FrozenMs>49,"single pose holds immediately");
for(var i=1;i<=8;i++) poseHistory.Store(1+i*.02f,i+1);
poseHistory.Store(1.16f,100);
poseHistory.Store(1.12f,200);
Check(poseHistory.Latest==100 && poseHistory.LatestTime==1.16f,"same timestamp replaces; stale pose ignored");
var fullHistory=poseHistory.Observe(1.01f,1.18f);
Check(fullHistory.BeforeOldest && !fullHistory.Underflow && Math.Abs(fullHistory.HistorySpanMs-140)<.01f,
    "ninth pose evicts the oldest; eight slots span seven intervals");
Check(!poseHistory.Observe(1.02f,1.18f).BeforeOldest && !poseHistory.Observe(1.16f,1.18f).Underflow,
    "history endpoints are covered");
var extrapolation=poseHistory.Observe(1.22f,1.23f);
Check(extrapolation.Underflow && extrapolation.FrozenMs==0 && Math.Abs(extrapolation.StateAgeMs-70)<.01f,
    "uncovered playback extrapolates while latest age uses host estimate");
Check(Math.Abs(poseHistory.Observe(1.31f,1.32f).FrozenMs-50)<.01f,"freeze starts only beyond extrapolation limit");
poseHistory.Clear();
Check(!poseHistory.Ready && poseHistory.LatestTime==0 && poseHistory.Observe(2,2).HistorySpanMs==0,"cleared history hides previous life");

#if THOIFNET_GAME_ASSERTIONS
RenderPose TestPose(float x,string sprite)=>new() {Position=new UnityEngine.Vector3(x,0,0),
    Rotation=UnityEngine.Quaternion.identity,AnimationId=1,AnimationTime=x,Sprite=sprite,
    Active=true,Visible=true,FlipX=x>0,FlipY=x<0,Loop=true,Particles=1};
bool Near(float actual,float expected)=>Math.Abs(actual-expected)<.001f;
Check(new PoseBuffer().Capacity==8,"default render history has eight slots");
foreach(var capacity in new[]{3,8,16})
{
    var buffer=new PoseBuffer(capacity);
    var newest=2*capacity;
    var oldest=capacity+1;
    for(var i=1;i<=newest;i++) buffer.Push(i,TestPose(i,i.ToString()));
    Check(buffer.Capacity==capacity && buffer.Sample(oldest-1).Stamp==oldest &&
        Near(buffer.Observe(oldest,newest).HistorySpanMs,(capacity-1)*1000),"full ring wraps at "+capacity);
    buffer.Push(newest,TestPose(newest+2,"replace"));
    buffer.Push(newest-1,TestPose(-1,"stale"));
    Check(buffer.LatestTime==newest && buffer.Latest.Sprite=="replace" &&
        buffer.Sample(newest).Position.x==newest+2 && buffer.SpriteAt(newest-1)==(newest-1).ToString(),
        "replace duplicate and discard stale after wrap at "+capacity);
    Check(Near(buffer.Sample(newest-.5f).Position.x,newest+.5f) &&
        Near(buffer.Sample(newest-.5f).AnimationTime,newest+.5f),
        "interpolate across ring boundary at "+capacity);
    Check(Near(buffer.Sample(newest+.05f).Position.x,newest+2.15f) &&
        Near(buffer.Sample(newest+1).Position.x,newest+2.3f) &&
        Near(buffer.Sample(newest+1).AnimationTime,newest+2.3f),
        "use wrapped previous slot and cap extrapolation at "+capacity);
    Check(buffer.SpriteAt(oldest-1)==oldest.ToString() && buffer.SpriteAt(newest-.5f)==(newest-1).ToString() &&
        buffer.Sample(newest-.5f).FlipX && !buffer.Sample(newest-.5f).FlipY &&
        buffer.SpriteAt(newest+1)=="replace","sprite selects previous sample across wrap at "+capacity);
    buffer.PushSparse(newest+4,TestPose(100,"sparse"),1);
    buffer.PushSparse(newest+4,TestPose(101,"sparse replaced"),1);
    buffer.PushSparse(newest+2,TestPose(-1,"stale sparse"),1);
    Check(buffer.SpriteAt(newest+2)=="replace" && buffer.Sample(newest+3).Stamp==newest+3 &&
        buffer.Sample(newest+3).Position.x==newest+2 &&
        Near(buffer.Sample(newest+3.5f).Position.x,(newest+2+101)*.5f) &&
        buffer.Latest.Sprite=="sparse replaced","sparse bridge, duplicate and stale at "+capacity);
}
var windWall=new PoseBuffer();
var windSpawn=TestPose(-21,"spawn");
windWall.Push(1,windSpawn);
var placedWind=TestPose(15,"placed");
placedWind.TrackWind(windWall.Latest,windSpawn.Position);
windWall.Push(2,placedWind);
Check(windWall.Sample(1.99f).Position.x==-21 && windWall.Sample(2).Position.x==15,
    "wind wall changes sides without drawing a line through the arena");
Check(windWall.Sample(2.05f).Position.x==15,"initial wind wall jump is not a velocity");
var movingWind=TestPose(13,"moving");
movingWind.TrackWind(windWall.Latest,windSpawn.Position);
windWall.Push(3,movingWind);
Check(Near(windWall.Sample(2.5f).Position.x,14),"wind wall resumes interpolation immediately");

Check(!windWall.Sample(1.8f).WindSegment && windWall.Sample(2.5f).WindSegment &&
    windWall.Sample(3).WindSegment,"skipping the placement sample still restarts wind emission once");
var nearRing=TestPose(-15,"near ring");
nearRing.TrackWind(windSpawn,windSpawn.Position);
Check(nearRing.Teleport && nearRing.WindSegment,"initial repositioning also cuts a short smoke bridge");
var sparseWind=TestPose(-9,"low frame rate");
sparseWind.TrackWind(nearRing,windSpawn.Position);
Check(!sparseWind.Teleport && sparseWind.WindSegment,"a sparse moving wind sample keeps its smoke");
var oneSlot=new PoseBuffer(1);
oneSlot.Push(1,TestPose(1,"first"));oneSlot.Push(2,TestPose(2,"second"));
Check(oneSlot.Sample(0).Position.x==2 && oneSlot.Sample(100).Position.x==2 &&
    oneSlot.SpriteAt(0)=="second","single-slot ring keeps latest without extrapolating");

var critical60Hz=new PoseBuffer(16);
var ordinary60Hz=new PoseBuffer(8);
var ordinary20Hz=new PoseBuffer(8);
int beforeOldest16=0,beforeOldest8=0;
for(var i=0;i<120;i++)
{
    float now=i/60f;
    critical60Hz.Push(now,default);
    ordinary60Hz.Push(now,default);
    if(i%3==0) ordinary20Hz.Push(i/60f,default);
    if(i<15) continue;
    if(critical60Hz.Observe(now-.180f,now).BeforeOldest) beforeOldest16++;
    if(ordinary60Hz.Observe(now-.180f,now).BeforeOldest) beforeOldest8++;
}
Check(Near(critical60Hz.Observe(1.8f,2).HistorySpanMs,250) && beforeOldest16==0 &&
    beforeOldest8==105,"60 Hz: 16 slots span 250 ms and cover all 105 frames at 180 ms playback");
Check(Near(ordinary20Hz.Observe(1.8f,2).HistorySpanMs,350),"20 Hz: eight slots span 350 ms");
var previousPose=TestPose(1,"allocated at setup");
var allocationBuffer=new PoseBuffer(16);
for(var pass=0;pass<2;pass++)
{
    allocationBuffer.Clear();
    var allocatedBefore=GC.GetAllocatedBytesForCurrentThread();
    for(var i=0;i<64;i++)
    {
        allocationBuffer.Push(i,previousPose);
        allocationBuffer.PushSparse(i+.25f,previousPose,.125f);
        _=allocationBuffer.Sample(i+.2f);
        _=allocationBuffer.SpriteAt(i+.2f);
        _=allocationBuffer.Observe(i+.2f,i+.25f);
    }
    var allocated=GC.GetAllocatedBytesForCurrentThread()-allocatedBefore;
    if(pass==1) Check(allocated==0,"warm render history write, sample and observation allocate zero bytes");
}

Check(PoseBuffer.IsCritical(EntityKind.Player,0,false) && PoseBuffer.IsCritical(EntityKind.Boss,0,false) &&
    PoseBuffer.IsCritical(EntityKind.Equipment,1,false) && PoseBuffer.IsCritical(EntityKind.BattleVisual,0,true),
    "player, boss, beam owner and battle visual flight trail are critical");
Check(!PoseBuffer.IsCritical(EntityKind.Bullet,0,false) && !PoseBuffer.IsCritical(EntityKind.Equipment,0,false) &&
    !PoseBuffer.IsCritical(EntityKind.BattleVisual,0,false) && !PoseBuffer.IsCritical(EntityKind.Effect,0,true),
    "ordinary bullets, beamless equipment and non-flight visuals keep ordinary capacity");
foreach(var capacity in new[]{8,16})
{
    var buffers=new PoseBuffer[2];
    Check(!PoseBuffer.PrepareForSpawn(buffers,capacity) && buffers.All(x=>x.Capacity==capacity),
        "allocate final capacity on spawn "+capacity);
    var previous=buffers[0];
    previous.Push(10,TestPose(10,"previous spawn"));
    previous.Push(11,TestPose(11,"previous sprite"));
    Check(!PoseBuffer.PrepareForSpawn(buffers,capacity) && ReferenceEquals(previous,buffers[0]) &&
        !previous.Ready && previous.SpriteAt(11)=="" && previous.Sample(11).Stamp==0,
        "reuse retains capacity and clears previous history "+capacity);
    previous.Push(1,TestPose(1,"new spawn"));
    Check(previous.Sample(11).Stamp==1 && previous.SpriteAt(11)=="new spawn","new life accepts earlier timestamp "+capacity);
    var otherCapacity=capacity==8?16:8;
    Check(PoseBuffer.PrepareForSpawn(buffers,otherCapacity) && buffers.All(x=>x.Capacity==otherCapacity && !x.Ready) &&
        !ReferenceEquals(previous,buffers[0]),"detect and correct pooled capacity mismatch "+capacity);
}

#endif

using(var emptyMetric=System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(new FrameHistogram().Report)))
    Check(emptyMetric.RootElement.GetProperty("P99").ValueKind==System.Text.Json.JsonValueKind.Null,"empty frame histogram unavailable");
var frameHistogram=new FrameHistogram();
foreach(var ms in new[]{5f,16.7f,16.8f,33.3f,33.4f,50f,50.1f,300f}) frameHistogram.Record(ms);
using(var frameReport=System.Text.Json.JsonDocument.Parse(System.Text.Json.JsonSerializer.Serialize(frameHistogram.Report)))
{
    var frame=frameReport.RootElement;
    Check(frame.GetProperty("P50").GetSingle()==33.25f && frame.GetProperty("P95").GetSingle()==50f &&
        frame.GetProperty("P99").GetSingle()==50f && frame.GetProperty("Max").GetSingle()==300,"frame histogram reports bounded percentiles and exact max");
    Check(frame.GetProperty("Over16_7Ms").GetInt64()==6 && frame.GetProperty("Over33_3Ms").GetInt64()==4 &&
        frame.GetProperty("Over50Ms").GetInt64()==2,"frame thresholds are strictly greater");
}


writer.Reset();Protocol.WriteInputAck(writer,7,31,42);
var ackBytes=writer.CopyData();
Check(ackBytes.Length==12 && Protocol.ReadInputAck(new NetDataReader(ackBytes))==(7u,31u,42u),
    "input ACK carries consumption identity only");
Reject(()=>Protocol.ReadActionResult(new NetDataReader(ackBytes)),"delivery ACK cannot decode as a native result");
var pendingActions=new PendingActions();
var localResults=new List<ActionResult>();
Check(pendingActions.TryAdd(31,32,1) && pendingActions.Count==1,"prediction remains pending after delivery ACK");
var acceptedSprint=new ActionResult(31,32,ActionStatus.Accepted,ActionMode.Sprint,99.125f);
var sprintEnd=new ActionResult(31,32,ActionStatus.Completed,ActionMode.Sprint,99.125f,2);
var acceptedFly=new ActionResult(32,32,ActionStatus.Accepted,ActionMode.Fly,99.250f);
foreach(var native in new[]{acceptedSprint,sprintEnd,acceptedFly,new ActionResult(32,32,ActionStatus.Cancelled,ActionMode.Fly,99.25f,2),
    new ActionResult(33,16,ActionStatus.Rejected),new ActionResult(34,16,ActionStatus.Expired),
    new ActionResult(35,16,ActionStatus.Cancelled),new ActionResult(36,16,ActionStatus.Accepted,ActionMode.Jump,99.5f),
    new ActionResult(37,64,ActionStatus.Accepted,ActionMode.Shoot,100f),new ActionResult(37,64,ActionStatus.Completed,ActionMode.Shoot,100f,2),
    new ActionResult(41,64,ActionStatus.Accepted,ActionMode.DefaultShoot,100f),
    new ActionResult(41,64,ActionStatus.Completed,ActionMode.DefaultShoot,100f,2),
    new ActionResult(41,64,ActionStatus.Cancelled,ActionMode.DefaultShoot,100f,2),
    new ActionResult(38,128,ActionStatus.Accepted,ActionMode.SpellE,100f),new ActionResult(39,256,ActionStatus.Accepted,ActionMode.SpellQ,100f)})
{
    writer.Reset();Protocol.WriteActionResult(writer,native);
    Check(Protocol.ReadActionResult(new NetDataReader(writer.CopyData())).Equals(native),"native result wire preserves status, mode, start and version: "+native.Status+"/"+native.Mode);
    Reject(()=>Protocol.ReadActionResult(new NetDataReader(writer.CopyData()[..^1])),"truncated native result");
}
Check(!pendingActions.Resolve(new ActionResult(31,16,ActionStatus.Rejected)),"wrong button cannot resolve a pending sprint");
Check(pendingActions.Resolve(acceptedSprint) && pendingActions.Count==1 && !pendingActions.Resolve(acceptedSprint),"accept sprint and await a newer termination");
Check(pendingActions.Resolve(sprintEnd) && pendingActions.Count==0 && !pendingActions.Resolve(acceptedSprint),"termination clears an active sprint and late accept cannot revive it");
Check(pendingActions.TryAdd(32,32,1) && pendingActions.Resolve(acceptedFly) && pendingActions.Count==1,"native fly is not a sprint rejection");
Check(pendingActions.Resolve(new ActionResult(32,32,ActionStatus.Cancelled,ActionMode.Fly,99.25f,2)) && pendingActions.Count==0,
    "active flight cancellation keeps its actual mode");
var shootResults=new List<ActionResult>();
Check(pendingActions.TryAdd(37,64,1) &&
    pendingActions.Resolve(new ActionResult(37,64,ActionStatus.Accepted,ActionMode.Shoot,100f)),"first native shot confirms the held action");
pendingActions.Expire(10,shootResults.Add);
Check(pendingActions.Count==1 && shootResults.Count==0,"an accepted hold does not time out while the button remains down");
pendingActions.Release(37,10);
pendingActions.Expire(12.001f,shootResults.Add);
Check(pendingActions.Count==0 && shootResults.Count==1 && shootResults[0].Status==ActionStatus.LocalTimedOut,
    "waiting for termination after release has a local deadline");
foreach(var status in new[]{ActionStatus.Rejected,ActionStatus.Expired,ActionStatus.Cancelled})
{
    Check(pendingActions.TryAdd(33,16,1) && pendingActions.Resolve(new ActionResult(33,16,status)) &&
        pendingActions.Count==0,"host terminal decision removes one request: "+status);
}
Check(pendingActions.TryAdd(36,16,1) && pendingActions.Resolve(new ActionResult(36,16,ActionStatus.Accepted,ActionMode.Jump,99.5f)) &&
    pendingActions.Count==0,"native jump acceptance completes its one-shot request");
Check(pendingActions.TryAdd(39,32,1) && pendingActions.TryAdd(40,16,2),"add pending actions with distinct deadlines");
pendingActions.Expire(3.001f,localResults.Add);
Check(localResults.Count==1 && localResults[0].Status==ActionStatus.LocalTimedOut && localResults[0].Version==0 &&
    !pendingActions.Resolve(new ActionResult(39,32,ActionStatus.Rejected)),"local timeout cannot turn into authoritative rejection");
pendingActions.Clear(localResults.Add);
Check(pendingActions.Count==0 && localResults[1].Status==ActionStatus.LocalCancelled,"local lifecycle cancellation clears unresolved requests");
for(uint id=1;id<=PendingActions.Capacity;id++) Check(pendingActions.TryAdd(id,32,1),"ledger slot "+id);
Check(!pendingActions.TryAdd(999,32,1) && pendingActions.Count==PendingActions.Capacity,"pending capacity is hard bounded");
writer.Reset();Protocol.WriteActionResult(writer,localResults[0]);
Reject(()=>Protocol.ReadActionResult(new NetDataReader(writer.CopyData())),"local timeout is not an authoritative wire status");

// P2 uses the same one-byte capabilities field and the same 16-byte F02 result.
foreach(byte flags in new byte[]{0,1,2,3,6,7})
    Check(Protocol.ReadPlayerCapabilities(new NetDataReader(new[]{flags}))==flags,$"protocol {Protocol.Version} player capabilities "+flags);
foreach(byte flags in new byte[]{4,5,8,255})
    Reject(()=>Protocol.ReadPlayerCapabilities(new NetDataReader(new[]{flags})),"invalid fire capabilities "+flags);
var iceShot=new ActionResult(17,64,ActionStatus.Accepted,ActionMode.DefaultShoot,12);
writer.Reset();Protocol.WriteActionResult(writer,iceShot);
Check(writer.Length==16,"default fire accepts within existing F02 result bytes");

var startup=new FireStartupLedger();
Check(startup.Begin(17,10,true),"default fire request starts at sample");
var fireIndex=startup.Find(17);
Check(startup.Present(fireIndex,10.01) && !startup.Present(fireIndex,10.02),"local startup and one-shot sound claim once");
Check(startup.Resolve(fireIndex,iceShot,10.11) && startup.At(fireIndex).State==FireStartupState.Confirmed &&
    Math.Abs(startup.At(fireIndex).FeedbackMs-10)<.001 && startup.Pending==0,"late native confirmation preserves first feedback");
Check(!startup.Present(fireIndex,10.12) && !startup.Resolve(fireIndex,iceShot,10.13) &&
    !startup.Begin(17,10.14,true),"repeated native confirmation and same-edge presentation are idempotent");
startup.Tick(13.10,false,_=>throw new Exception("settled fire should not terminate again"));
Check(startup.Find(17)>=0,"settled identity retained for delayed delivery");
startup.Tick(13.12,false,_=>throw new Exception("a tombstone needs no cleanup"));
Check(startup.Find(17)<0,"settled dedupe window has an upper bound");

foreach(bool enabled in new[]{false,true})
{
    Check(startup.Begin(17,20,enabled),"begin fire with capability "+enabled);
    fireIndex=startup.Find(17);
    Check(startup.CanPresent(fireIndex)==enabled,"only preview-enabled input can render before authority");
    Check(startup.Resolve(fireIndex,iceShot,20.005) && startup.Present(fireIndex,20.015) &&
        !startup.Present(fireIndex,20.016),"accepted before first frame shares the one-shot claim");
    startup.Clear();
}
foreach(var reason in new[]{"cooldown","resources","hit","death","cutscene","pause","camp UI","retry","equipment"})
{
    Check(startup.Begin(17,30,true),"pending shot before "+reason);
    fireIndex=startup.Find(17);
    Check(startup.Present(fireIndex,30.01),"render speculative shot before "+reason);
    Check(startup.Resolve(fireIndex,new ActionResult(17,64,ActionStatus.Rejected),30.02) &&
        startup.At(fireIndex).State==FireStartupState.Rejected && !startup.CanPresent(fireIndex) &&
        !startup.Resolve(fireIndex,iceShot,30.03) && startup.Pending==0,"rejected preview has no render claim after "+reason);
    startup.Clear();
}
foreach(var reason in new[]{"pause","death","revival","same-stage retry","weapon change","scene change","leave"})
{
    Check(startup.Begin(17,40,true),"pending shot before "+reason);
    fireIndex=startup.Find(17);
    var stopped=0;
    startup.Tick(40.01,true,index=>{Check(index==fireIndex,"cancel the original edge for "+reason);stopped++;});
    Check(stopped==1 && startup.Pending==0 && startup.At(fireIndex).State==FireStartupState.Cancelled &&
        !startup.CanPresent(fireIndex) && !startup.Resolve(fireIndex,iceShot,40.02),"lifecycle discards pending preview for "+reason);
    startup.Clear();
    Check(startup.Find(17)<0,"reset removes the old identity for "+reason);
}
Check(startup.Begin(17,50,true),"begin wall-clock timeout");
fireIndex=startup.Find(17);
var timedOut=0;
startup.Tick(50.44,false,_=>timedOut++);
Check(timedOut==0 && startup.Pending==1,"not expired before the local deadline");
startup.Tick(50.46,false,_=>timedOut++);
Check(timedOut==1 && startup.Pending==0 && startup.At(fireIndex).State==FireStartupState.LocalTimedOut &&
    !startup.Resolve(fireIndex,new ActionResult(17,64,ActionStatus.Rejected),50.47) &&
    !startup.Resolve(fireIndex,iceShot,50.48),"late authority cannot relabel a local timeout or restart the preview");
Check(startup.Begin(18,50.50,true) && startup.Resolve(startup.Find(18),new ActionResult(18,64,ActionStatus.Expired),50.60) &&
    startup.At(startup.Find(18)).State==FireStartupState.Expired,"F03 expiry has its own terminal state");
startup.Clear();
for(uint edge=1;edge<=FireStartupLedger.PendingCapacity;edge++)
    Check(startup.Begin(edge,60,true),"admit pending fire slot "+edge);
Check(!startup.Begin(999,60,true) && startup.Pending==FireStartupLedger.PendingCapacity,"fire pending capacity is hard bounded");
startup.Clear();
for(uint edge=1;edge<=FireStartupLedger.Capacity;edge++)
    Check(startup.Begin(edge,70,true) && startup.Resolve(startup.Find(edge),new ActionResult(edge,64,ActionStatus.Cancelled),70.01),
        "keep settled fire slot "+edge);
Check(!startup.Begin(999,72,true) && !startup.Begin(1,72,true),"full tombstone window never evicts live dedupe identities");
startup.Tick(73.02,false,_=>throw new Exception("settled fire tombstones do not notify on eviction"));
Check(startup.Begin(999,73.02,true),"expired tombstones release capacity");

// Send real reliable edge batches through a stalled loopback link, then exercise
// the same clock and per-button reconciliation that run ahead of Unity input.
{
    var hostEvents=new EventBasedNetListener();
    var guestEvents=new EventBasedNetListener();
    var hostNet=new NetManager(hostEvents){AutoRecycle=true,ChannelsCount=Protocol.ChannelsCount,UpdateTime=2};
    var guestNet=new NetManager(guestEvents){AutoRecycle=true,ChannelsCount=Protocol.ChannelsCount,UpdateTime=2};
    NetPeer hostPeer=null,guestPeer=null;
    byte[] recovered=null;
    hostEvents.ConnectionRequestEvent+=request=>request.AcceptIfKey("f03-protocol-24");
    hostEvents.PeerConnectedEvent+=peer=>hostPeer=peer;
    guestEvents.PeerConnectedEvent+=peer=>guestPeer=peer;
    hostEvents.NetworkReceiveEvent+=(_,reader,channel,delivery)=>{
        Check(channel==Protocol.InputChannel && delivery==DeliveryMethod.ReliableOrdered,"F03 uses the ordered input stream");
        recovered=reader.GetRemainingBytes();
    };
    try
    {
        Check(hostNet.Start(0) && guestNet.Start(0),"F03 starts loopback endpoints");
        guestNet.Connect("127.0.0.1",hostNet.LocalPort,"f03-protocol-24");
        var clock=Stopwatch.StartNew();
        while((hostPeer==null || guestPeer==null) && clock.ElapsedMilliseconds<5000)
        {hostNet.PollEvents();guestNet.PollEvents();Thread.Sleep(2);}
        Check(hostPeer!=null && guestPeer!=null,"F03 connects loopback endpoints");

        foreach(var delayMs in new[]{300,1000,2500})
        {
            const uint epoch=7;
            var backlog=new (ushort Button,ushort Held)[]{(32,32),(32,0),(16,16),(16,0),(64,64),(64,0)};
            writer.Reset();writer.Put((byte)Message.InputEdges);writer.Put(epoch);writer.Put((byte)backlog.Length);
            for(var i=0;i<backlog.Length;i++)
                Protocol.WriteEdge(writer,(uint)i+1,backlog[i].Button,
                    new InputSample((uint)i+1,backlog[i].Held,0,0,0,0,0,0,0,0),10f+i*.01f);

            recovered=null;
            hostNet.SimulationPacketLossChance=100;
            hostNet.SimulatePacketLoss=true;
            var attemptsBefore=guestPeer.GetReliableRetransmissions(Protocol.InputChannel,true);
            clock.Restart();
            guestPeer.Send(writer,Protocol.InputChannel,DeliveryMethod.ReliableOrdered);
            while(clock.ElapsedMilliseconds<delayMs)
            {hostNet.PollEvents();guestNet.PollEvents();Thread.Sleep(2);}
            Check(recovered==null,"F03 reliable batch does not arrive during stall "+delayMs);
            hostNet.SimulatePacketLoss=false;
            while(recovered==null && clock.ElapsedMilliseconds<delayMs+3000)
            {hostNet.PollEvents();guestNet.PollEvents();Thread.Sleep(2);}
            var attempts=guestPeer.GetReliableRetransmissions(Protocol.InputChannel,true)-attemptsBefore;
            Check(recovered!=null && attempts>0,"F03 confirms retransmission and delivery after stall "+delayMs);

            var batch=new NetDataReader(recovered);
            Check(batch.GetByte()==(byte)Message.InputEdges && batch.GetUInt()==epoch,"F03 stays in the same epoch");
            var size=Protocol.ReadEdgeCount(batch,16,false);

            uint consumed=0;
            var holds=new InputHolds();
            holds.LoseStream();holds.BeginSample(64);holds.Observe(InputHolds.Index(64),19);
            var guestClock=new NetworkTiming();
            var receipt=60f+(float)clock.Elapsed.TotalSeconds;
            guestClock.ObserveGuestClock(9.9f,59.9f);
            guestClock.ObserveGuestClock(9.92f,59.92f);
            guestClock.ObserveGuestClock(9.94f,59.94f);
            guestClock.ObserveGuestClock(receipt-50f,receipt);
            for(var i=0;i<size;i++)
            {
                var (id,button,input,sampled)=Protocol.ReadEdge(batch);
                var down=(input.Buttons&button)!=0;
                var disposition=InputEdgeDelivery.Classify(epoch,epoch,id,consumed,false,down,
                    guestClock.GuestAgeLowerBound(sampled,receipt,receipt),holds.Superseded(button,input.Sequence,down));
                Check(disposition==(down?EdgeDisposition.Expired:button==64?EdgeDisposition.Cancelled:EdgeDisposition.Deliver),
                    "old activation expires and release just reconciles after "+delayMs+" ms: "+button+"/"+down);
                consumed=id;holds.Consume(button,input.Sequence,false);
                Check(holds.Held==64,"old sprint/jump cannot stick and old shoot cannot replace the recovered hold");
            }
            Check(consumed==6,"terminal decisions advance the waterline");
            Check(InputEdgeDelivery.Classify(epoch,epoch,6,consumed,false,true,0,false)==EdgeDisposition.Ignore &&
                InputEdgeDelivery.Classify(epoch-1,epoch,7,consumed,false,true,0,false)==EdgeDisposition.Ignore,"stale epoch and duplicate stay ignored");
            foreach(var (id,sequence,down) in new[]{(7u,21u,true),(8u,22u,false)})
            {
                Check(InputEdgeDelivery.Classify(epoch,epoch,id,consumed,false,down,0,holds.Superseded(32,sequence,down))==EdgeDisposition.Deliver,
                    "new sequence delivers after the stalled batch");
                consumed=id;holds.Consume(32,sequence,down);
                Check(holds.Held==(down?96:64),"new short press and release preserve recovered shoot");
            }
            Console.WriteLine($"F03 protocol {Protocol.Version} stall={delayMs}ms received={clock.ElapsedMilliseconds}ms retransmissions={attempts} old starts expired, recovered held={holds.Held}");
        }
    }
    finally {guestNet.Stop();hostNet.Stop();}
}

foreach(var (up,downlink) in new[]{(.020f,.100f),(.100f,.020f)})
{
    var guestClock=new NetworkTiming();
    var holds=new InputHolds();
    holds.BeginSample(0);holds.Observe(1,12); // newer release sample already arrived
    const float k=70;
    float sampled=80+downlink-k; // Host starts the exchange at 80 seconds.
    var coldAge=guestClock.GuestAgeLowerBound(sampled,80+downlink+up,80+downlink+up+.010f);
    Check(InputEdgeDelivery.Classify(1,1,1,0,false,true,coldAge,holds.Superseded(32,11,true))==EdgeDisposition.Deliver,
        "cold asymmetric connection still accepts a reordered short tap "+up+"/"+downlink);
    for(int i=0;i<5;i++) guestClock.ObserveGuestClock(sampled+i*.016f,sampled+k+i*.016f+up);
    var arrival=sampled+.2f+k+up+.040f;
    var age=guestClock.GuestAgeLowerBound(sampled+.2f,arrival,arrival+.010f);
    Check(age>=0 && age<=up+.0501f &&
        InputEdgeDelivery.Classify(1,1,1,0,false,true,age,holds.Superseded(32,11,true))==EdgeDisposition.Deliver,
        "converged asymmetric clock respects delay and a newer continuous sample cannot cancel a short tap");
    holds.Consume(32,11,true);
    Check((holds.Held&32)==0,"short press activates once and sampled release keeps held clear");
    var localAge=guestClock.GuestAgeLowerBound(sampled,sampled+k+up,sampled+k+up+.250f);
    Check(InputEdgeDelivery.Classify(1,1,2,1,true,true,localAge,false)==EdgeDisposition.Expired,
        "known host receive residence is enough to expire a queued activation");
}
{
    var holds=new InputHolds();
    holds.BeginSample(48);holds.Observe(0,30);holds.Observe(1,31);
    holds.Consume(16,30,true);holds.Consume(32,31,true);
    Check(holds.Held==48,"jump and long sprint holds follow accepted press revisions");
    Check(holds.Superseded(32,29,false),"old sprint release cannot clear newer press");
    holds.Consume(32,29,false);
    Check(holds.Held==48,"old release preserves the newer long press");
    holds.LoseStream();
    Check(holds.Held==0,"interrupted stream releases all live controls");
    holds.BeginSample(112);holds.Observe(0,30);holds.Observe(1,31);holds.Observe(2,32);
    Check(holds.Held==112,"same valid jump/sprint holds and current shooting can recover without activating a press");
    Check(holds.Superseded(64,28,true) && holds.Superseded(64,29,false),"old reliable shooting edges cannot replace the recovered hold");
    holds.Consume(64,28,false);holds.Consume(64,29,false);
    Check(holds.Held==112,"shoot stays held on its current sample");
    holds.BeginSample(96);holds.Observe(0,33);holds.Observe(1,31);holds.Observe(2,32);
    Check(holds.Held==96,"jump release reconciles independently from shoot and sprint");
    holds.BeginSample(32);holds.Observe(2,34);
    Check(holds.Held==32,"sampled release stops recovered shooting");
    holds.BeginSample(96);holds.Observe(2,35);
    Check(!holds.Superseded(64,35,true) && holds.Held==32,"the next fresh shoot press retains its action identity");
    holds.Consume(64,35,true);
    Check(holds.Held==96,"the next shoot press establishes a normal hold");
    holds.Clear();holds.BeginSample(32);holds.Observe(1,10);holds.Consume(32,10,false);
    Check(holds.Held==0,"expired press remains suppressed even when sampled held");
    holds.Consume(32,11,false);
    Check(holds.Held==0,"release after the expired press stays released");
    holds.BeginSample(32);holds.Observe(1,12);holds.Consume(32,12,true);
    Check(holds.Held==32,"fresh sprint hold recovers after an expired activation");
}
{
    const ushort shoot=InputHolds.Shoot, right=2, left=1, mouse=512;
    var running=new InputSample(40,right|shoot,32767,0,32767,0,0,32767,0,0);
    var release=new InputSample(41,left|mouse,-32767,0,-32767,0,32767,0,12,18);
    var recovered=new InputSample(42,right,32767,0,0,0,0,-32767,0,0);
    var input=new RemoteInputState();
    var press=new ActionResult(5,shoot,ActionStatus.Accepted,ActionMode.Shoot,10);
    var pending=new PendingActions();
    Check(input.ReceiveContinuous(running,10,new uint[]{0,0,40,0,0}),"PR19 accepts live continuous movement");
    input.Holds.Consume(shoot,40,true);
    Check(input.ForApply(input.Held).Buttons==(right|shoot) && input.ForApply(input.Held).AimY==32767 &&
        pending.TryAdd(press.Edge,shoot,10) && pending.Resolve(press),"PR19 starts with movement, aim and an active shot");

    input.Expire(10.301f);
    Check(input.Expired && input.ForApply(input.Held).Equals(default(InputSample)),"PR19 timeout stops P2 and clears every control");
    Check(InputEdgeDelivery.Classify(1,1,6,5,false,false,.250f,input.Holds.Superseded(shoot,release.Sequence,false))==EdgeDisposition.Deliver,
        "PR19 still delivers the late release to settle the hold");
    input.Holds.Consume(shoot,release.Sequence,false);
    Check(Protocol.Newer(release.Sequence,input.Sequence) && !input.ReceiveEdgeSample(release,shoot,false,.250f,10.31f) &&
        input.Sequence==running.Sequence,"PR19 release advances only the button watermark, even with a newer movement sample");
    var immediate=default(InputSample);
    input.ApplyEdge(shoot,false,0,0,(sample,_)=>immediate=sample);
    Check(immediate.Equals(default(InputSample)) && input.Holds.Superseded(shoot,release.Sequence,true),
        "PR19 release applies zero direction and aim in the receive frame and consumes the release revision");
    var ended=press.End(input.ShotEnd(false).Value);
    Check(ended.Status==ActionStatus.Cancelled && ended.Mode==press.Mode && ended.Version==2 &&
        pending.Resolve(ended) && pending.Count==0,"PR19 cancels and settles the active shot exactly by its original identity");
    for(var frame=1;frame<=4;frame++)
    {
        input.Expire(10.31f+frame/60f);
        Check(input.Expired && input.ForApply(input.Held).Equals(default(InputSample)),"PR19 later frame stays neutral "+frame);
    }
    Check(input.ReceiveContinuous(recovered,10.4f,new uint[]{0,0,41,0,0}) && !input.Expired &&
        input.ForApply(input.Held).Equals(recovered),"PR19 fresh continuous movement and aim resume with the released button clear");

    input.Clear();
    input.ReceiveContinuous(running,20,new uint[]{0,0,40,0,0});
    input.Holds.Consume(shoot,40,true);
    input.Holds.Consume(shoot,release.Sequence,false);
    Check(!input.ReceiveEdgeSample(release,shoot,false,.250f,20.05f) && input.ForApply(input.Held).Buttons==right &&
        input.ForApply(input.Held).MoveX==32767 && input.ShotEnd(false)==ActionStatus.Completed,
        "PR19 aged release ends the shot without replacing a live movement sample");
    Check(input.ReceiveEdgeSample(release,shoot,false,.050f,20.06f) && input.ForApply(input.Held).Equals(release),
        "PR19 fresh online release retains immediate edge movement and aim");
}
foreach(var continuousFirst in new[]{false,true})
{
    const ushort jump=16, shoot=InputHolds.Shoot, right=2, left=1, mouse=512;
    var moving=new InputSample(50,right,32767,0,32767,0,0,32767,0,0);
    var recovered=new InputSample(52,left|jump,-32767,0,0,-32767,-32767,0,0,0);
    var press=new InputSample(51,right|jump|mouse,32767,0,32767,0,32767,0,12,18);
    var input=new RemoteInputState();
    var applied=default(InputSample);
    var buffer=0f;
    var jumpDowns=0;
    var jumps=0;
    var order=continuousFirst?"continuous first":"edge first";
    // Stand in for Unity's native down callback and consume its buffer on the next physics step.
    void Apply(InputSample sample,ushort actionDown)
    {
        if((actionDown&sample.Buttons&jump)!=0 && (applied.Buttons&jump)==0)
        {
            jumpDowns++;
            buffer=.1f;
        }
        applied=sample;
    }

    input.ReceiveContinuous(moving,30,new uint[5]);
    input.Expire(30.31f);
    Apply(input.ForApply(input.Held),shoot);
    Check(input.Expired && applied.Equals(default(InputSample)),"PR19 "+order+" stops on timeout");

    if(continuousFirst)
    {
        Check(input.ReceiveContinuous(recovered,30.32f,new uint[]{51,0,0,0,0}),"PR19 continuous first restores the movement stream");
        Apply(input.ForApply(input.Held),shoot);
        Check(applied.Buttons==left && applied.MoveX==-32767 && jumpDowns==0,"PR19 continuous sample applies only movement before the jump edge");
    }
    var previousHeld=input.Held;
    var disposition=InputEdgeDelivery.Classify(1,1,7,6,false,true,.05f,input.Holds.Superseded(jump,press.Sequence,true));
    Check(disposition==EdgeDisposition.Deliver,"PR19 "+order+" delivers the fresh press");
    input.Holds.Consume(jump,press.Sequence,true);
    Check(!input.ReceiveEdgeSample(press,jump,true,.05f,30.33f) && input.Sequence==(continuousFirst?52u:50u),
        "PR19 "+order+" discards movement and aim from the press");
    input.ApplyEdge(jump,true,previousHeld,applied.Buttons,Apply);
    var expected=continuousFirst?recovered:new InputSample(0,jump,0,0,0,0,0,0,0,0);
    Check(applied.Equals(expected) && jumpDowns==1,"PR19 "+order+" applies only the fresh movement state and one jump press");
    input.Expire(30.34f);
    Apply(input.ForApply(input.Held),shoot);
    Check(input.Expired!=continuousFirst && applied.Equals(expected) && input.JumpEnd(false,ref buffer)==null && buffer>0,
        "PR19 "+order+" host frame preserves the native jump buffer");
    if(buffer>0) {jumps++;buffer=0;}
    Check(jumps==1,"PR19 "+order+" consumes that buffer once");

    if(!continuousFirst)
        Check(input.ReceiveContinuous(recovered,30.35f,new uint[]{51,0,0,0,0}),"PR19 edge first restores the movement stream on the next frame");
    Check(InputEdgeDelivery.Classify(1,1,7,7,true,true,.07f,input.Holds.Superseded(jump,press.Sequence,true))==EdgeDisposition.Ignore,
        "PR19 "+order+" ignores the redundant copy of the consumed press");
    Apply(input.ForApply(input.Held),shoot);
    Check(!input.Expired && applied.Equals(recovered) && jumpDowns==1 && buffer==0,
        "PR19 "+order+" keeps fresh movement and aim without refilling the jump buffer");
}
{
    const ushort jump=16, shoot=InputHolds.Shoot;
    var input=new RemoteInputState();
    input.ReceiveContinuous(new InputSample(60,0,0,0,0,0,0,0,0,0),40,new uint[5]);
    input.Expire(40.31f);
    var freshShot=new InputSample(61,shoot,0,0,0,0,0,0,0,0);
    input.Holds.Consume(shoot,freshShot.Sequence,true);
    input.ReceiveEdgeSample(freshShot,shoot,true,.05f,40.32f);
    var oldJumpBuffer=.1f;
    Check(input.Expired && input.Held==shoot && input.ShotEnd(false)==null,
        "PR19 fresh shoot intent survives the frame while the movement stream is expired");
    Check(input.JumpEnd(false,ref oldJumpBuffer)==ActionStatus.Cancelled && oldJumpBuffer==0,
        "PR19 a fresh shot does not revive a jump buffered before the timeout");
    var freshJump=new InputSample(62,jump,0,0,0,0,0,0,0,0);
    input.Holds.Consume(jump,freshJump.Sequence,true);
    input.ReceiveEdgeSample(freshJump,jump,true,.05f,40.33f);
    var freshJumpBuffer=.1f;
    input.Expire(40.64f);
    Check(input.Held==0 && input.ShotEnd(false)==ActionStatus.Cancelled &&
        input.JumpEnd(false,ref freshJumpBuffer)==ActionStatus.Cancelled && freshJumpBuffer==0,
        "PR19 another timeout clears post-timeout actions if the stream never resumes");
}
{
    var timeline=new SpriteTimeline();
    timeline.Reset(8,"initial");
#if THOIFNET_GAME_ASSERTIONS
    var poses=new PoseBuffer();
    poses.Push(9,new RenderPose {Sprite="initial"});
#endif
    writer.Reset();Protocol.WriteVisual(writer,17,30,0,1,9,"target");
    var visual=Protocol.ReadVisual(new NetDataReader(writer.CopyData()));
    Check(visual==(17u,30u,(ushort)0,1u,9f,"target"),"Visual carries epoch, life, node, revision and host time");
    Check(timeline.Push(visual.Revision,visual.Time,visual.Sprite,12),"late Visual queues without another snapshot");
    Check(timeline.Sample(8.99f)=="initial" && timeline.Sample(9)=="target",
        "independent sprite playback switches a stationary entity at the effective time");
#if THOIFNET_GAME_ASSERTIONS
    Check(poses.Sample(9).Sprite=="initial","sprite playback leaves the render pose unchanged");
#endif
    Check(ReplicaPresentation.SpriteReady(true,true,timeline.Sample(9),"target"),"real target remains the first-frame sprite criterion");
    Check(!timeline.Push(1,9,"duplicate",12) && !timeline.Push(0,10,"old",12),"duplicate and old revisions are ignored");
    writer.Reset();Protocol.WriteVisual(writer,17,30,0,2,10,"");
    var clearVisual=Protocol.ReadVisual(new NetDataReader(writer.CopyData()));
    Check(timeline.Push(clearVisual.Revision,clearVisual.Time,clearVisual.Sprite,12) && timeline.Sample(9.99f)=="target" &&
        timeline.Sample(10)=="","empty sprite clears at the effective time");
    Check(!timeline.Push(3,12,"dead",12),"Visual at or after the end of life is ignored");
    Check(timeline.Push(3,11,"previous life",12),"queue a future old-life update");
    timeline.Reset(13,"new pool use");
    Check(timeline.Sample(13)=="new pool use" && !timeline.Push(4,11,"late old life",20) &&
        timeline.Push(1,14,"new life revision one",20),"pool reuse clears both pending visuals and revision");
    timeline=new SpriteTimeline();timeline.Reset(15,"retry");
    Check(timeline.Sample(16)=="retry" && timeline.Push(1,16,"retry change",20) && timeline.Sample(16)=="retry change",
        "same-scene retry begins with the new descriptor and revision zero");
}

Check(Protocol.ChannelsCount==5,"five reliable channels");
foreach(var (channel,types) in new[]{
    (Protocol.ControlChannel,new[]{Message.Pause,Message.PauseRequest,Message.Lobby,Message.TradeState,Message.HeroScene,Message.Prepare,Message.HeroTerminal}),
    (Protocol.WorldChannel,new[]{Message.Spawn,Message.Despawn,Message.Visual,Message.Environment,Message.EnvironmentSprite,Message.EffectState,Message.CampSceneNodes,Message.PlayerBeam}),
    (Protocol.InputChannel,new[]{Message.InputEdges,Message.InputAck}),
    (Protocol.ActionChannel,new[]{Message.Action,Message.ActionResult}),
    (Protocol.PairChannel,new[]{Message.PairHello,Message.PairOffer,Message.PairFetch,Message.PairRecord,Message.PairEnd,Message.PairAck})})
    foreach(var type in types)
    {
        Check(Protocol.ValidDelivery(type,channel,DeliveryMethod.ReliableOrdered),"reliable route "+type);
        Check(!Protocol.ValidDelivery(type,(byte)((channel+1)%Protocol.ChannelsCount),DeliveryMethod.ReliableOrdered),"wrong reliable route "+type);
    }
Check(Protocol.ValidDelivery(Message.HeroViewMotion,0,DeliveryMethod.Unreliable) &&
    !Protocol.ValidDelivery(Message.HeroViewMotion,0,DeliveryMethod.ReliableOrdered),"fixed animation latest-only route");
Check(!Protocol.ValidDelivery(Message.PairRecord,0,DeliveryMethod.Unreliable) &&
    !Protocol.ValidDelivery(Message.InputEdges,0,DeliveryMethod.Unreliable),"ordered history and edge delivery enforced");
foreach(var type in new[]{Message.BeginHero,Message.HeroScene,Message.CampState,Message.RewardChoice,Message.TradeState,Message.HeroTerminal})
{
    Check(Protocol.WaitForRevision(type,83,82,false),"wait until local persistence "+type);
    Check(Protocol.WaitForRevision(type,83,83,true),"keep dependency order "+type);
    Check(!Protocol.WaitForRevision(type,83,83,false),"release exactly at required revision "+type);
}
foreach(var type in new[]{Message.Pause,Message.PauseRequest,Message.InputEdges,Message.InputAck,Message.Action,Message.CombatTip})
    Check(!Protocol.WaitForRevision(type,83,0,true),"independent message bypasses pending persistence "+type);
writer.Reset();writer.Put(83);Check(Protocol.ReadRequiredRevision(new NetDataReader(writer))==83,"revision wire value");
Reject(()=>Protocol.ReadRequiredRevision(new NetDataReader(new byte[3])),"truncated required revision");
writer.Reset();writer.Put(-1);Reject(()=>Protocol.ReadRequiredRevision(new NetDataReader(writer)),"negative required revision");
const int reliableMtu=1014;
Check(Protocol.PairFrameBudget(0,0,reliableMtu)==4*reliableMtu,"pair byte quota per frame");
Check(Protocol.PairFrameBudget(5,2,reliableMtu)==reliableMtu && Protocol.PairFrameBudget(5,3,reliableMtu)==0,"pair in-flight and queued pressure both consume slots");
int historyQueued=0,historySent=0,historyFrames=0;
while(historySent<300)
{
    if(historyFrames%4==0) historyQueued=0;
    int allowed=Protocol.PairFrameBudget(0,historyQueued,reliableMtu)/reliableMtu;
    Check(allowed<=4 && historyQueued+allowed<=8,"bounded history while ACKs are stalled, frame "+historyFrames);
    historyQueued+=allowed;historySent+=Math.Min(300-historySent,allowed);historyFrames++;
}
Check(historyFrames>75 && historySent==300,"300 history records paced across frames");
writer.Reset();writer.Put(false);writer.Put(new byte[reliableMtu-2]);
Check(!Protocol.ReadPairChunk(new NetDataReader(writer),0),"partial history record chunk");
writer.Reset();writer.Put(true);writer.Put((byte)0);
Check(Protocol.ReadPairChunk(new NetDataReader(writer),66),"one-byte final history chunk");
Reject(()=>Protocol.ReadPairChunk(new NetDataReader(writer),0),"undersized history record");
Reject(()=>Protocol.ReadPairChunk(new NetDataReader(writer),Protocol.PairRecordLimit),"oversized history record");
Reject(()=>Protocol.ReadPairChunk(new NetDataReader(new byte[Protocol.MaxDatagram]),0),"oversized history datagram");
Reject(()=>Protocol.ReadPairChunk(new NetDataReader(new byte[]{2,0}),66),"invalid history chunk marker");
Check(Protocol.RegularSnapshotBudget(0,0,1000)==8000 && Protocol.RegularSnapshotBudget(0,8,1000)==2000 &&
    Protocol.RegularSnapshotBudget(12000,8,1000)==0,"ordinary visual quota yields to backlog and priority bytes");
#if THOIFNET_GAME_ASSERTIONS
{
    var skeleton=new Spine.SkeletonData();
    foreach(var name in new[]{"idle","fire"})
        skeleton.Animations.Add(new Spine.Animation(name,new Spine.ExposedList<Spine.Timeline>(),1));
    var index=SkeletonAnimationIndex.For(skeleton);
    Check(ReferenceEquals(index,SkeletonAnimationIndex.For(skeleton)) &&
        !ReferenceEquals(index,SkeletonAnimationIndex.For(new Spine.SkeletonData())),"B03 animation table follows SkeletonData identity");
    Check(index.Count==2 && index[(ushort)0]=="" && index[(ushort)1]=="idle" && index["fire"]==2,
        "B03 animation IDs are one-based in source order");
    Check(ReferenceEquals(SkeletonAnimationIndex.For(null),SkeletonAnimationIndex.For(null)) &&
        SkeletonAnimationIndex.For(null).Count==0,"B03 non-skeletons share the empty index");
    var emptyIndex=SkeletonAnimationIndex.For(null);
    emptyIndex.Validate(0,7,3);
    Reject(()=>emptyIndex.Validate(1,7,3),"B03 empty table rejects clips");
    index.Validate(0,7,3);index.Validate(1,7,3);index.Validate(2,7,3);
    Reject(()=>index.Validate(3,7,3),"B03 count+1 is a protocol error");
    var coldHistory=new PoseBuffer();
    coldHistory.Push(1,new RenderPose {AnimationId=3});
    coldHistory.Push(2,new RenderPose {AnimationId=1});
    Reject(()=>coldHistory.ValidateAnimations(index,7,3),"B03 cold creation checks older cached poses");
    var stateData=new Spine.AnimationStateData(skeleton);
    var first=new Spine.AnimationState(stateData).SetAnimation(0,"idle",true);
    var second=new Spine.AnimationState(stateData).SetAnimation(0,"idle",true);
    first.TrackTime=.5f;
    Check(second.TrackTime==0 && ReferenceEquals(first.Animation,second.Animation),"B03 shared animation data keeps playback independent");
}
#endif
Check((byte)Message.HudValues==66 && (byte)Message.HudAppearance==67 &&
    Protocol.ValidDelivery(Message.HudValues,0,DeliveryMethod.Unreliable) &&
    Protocol.ValidDelivery(Message.HudAppearance,0,DeliveryMethod.ReliableOrdered) &&
    !Protocol.ValidDelivery(Message.TestHudPositions,0,DeliveryMethod.Unreliable),"HUD values, assets and test positions use distinct routes");
var stageLook=new HudAppearance(4,7,("Boss","Background","Portrait","Spell","Stage","Total"));
writer.Reset();Protocol.WriteHudAppearance(writer,stageLook);
var lookReader=new NetDataReader(writer.CopyData());
var roundTripLook=Protocol.ReadHudAppearance(lookReader);
Check(roundTripLook.Matches(4,7) && roundTripLook.Assets==stageLook.Assets && lookReader.AvailableBytes==0,
    "HUD appearance round trips all six strings");
writer.Reset();writer.Put(4u);writer.Put(88u);writer.Put(7u);writer.Put((byte)3);
var hudHeader=Protocol.ReadHudValuesHeader(new NetDataReader(writer.CopyData()));
Check(hudHeader==(4u,88u,7u,(byte)3),"HUD values header decodes without an appearance packet");
HudAppearance receivedLook=default;
Check(!receivedLook.Matches(hudHeader.Epoch,hudHeader.Appearance) &&
    roundTripLook.NewerThan(4,receivedLook),"HUD values advance while appearance is in flight");
receivedLook=roundTripLook;
Check(!new HudAppearance(4,6,stageLook.Assets).NewerThan(4,receivedLook) &&
    !receivedLook.NewerThan(5,default) && receivedLook.Matches(hudHeader.Epoch,hudHeader.Appearance),
    "HUD accepts the recovered appearance and rejects stale versions and epochs");
Check(new HudAppearance(4,8,stageLook.Assets).NewerThan(4,receivedLook) && !receivedLook.Matches(4,8) &&
    receivedLook.Matches(4,7),"HUD appearance and values can arrive in either order");
var nextLook=new HudAppearance(4,8,("Boss","Background","Portrait","Next Spell","Next Stage","Total"));
Check(receivedLook.ShowBoss(100,4,7) && !receivedLook.ShowBoss(150,4,8) && nextLook.ShowBoss(150,4,8),
    "HUD hides the boss panel when new health arrives before the matching stage name and icon");
writer.Reset();Protocol.WriteHeroNodeMotion(writer,7,42,-12,1.3f,2,90,147,0x0102ff90);
Check(writer.Length==Protocol.HeroNodeMotionSize &&
    Protocol.ReadHeroNodeMotion(new NetDataReader(writer.CopyData()))==(7,42,-12,1.3f,2,90,147,0x0102ff90),
    "child motion round trips pose and graphic color");
Check(!Protocol.AcceptHeroNodeMotion(7,8,50,40) && !Protocol.AcceptHeroNodeMotion(9,8,50,40) &&
    !Protocol.AcceptHeroNodeMotion(8,8,39,40),"child motion rejects old/future layouts and reordered samples");
Check(Protocol.AcceptHeroNodeMotion(8,8,51,40) && Protocol.AcceptHeroNodeMotion(8,8,51,null),
    "repeated final child pose restores a lost sample or joins after the baseline");
writer.Reset();Protocol.WriteHeroMotion(writer,new HeroViewMotion(.5f,192,255,128,1.1f,.4f,64,32));
var motionBytes=writer.CopyData();var motion=Protocol.ReadHeroMotion(new NetDataReader(motionBytes));
Check(motionBytes.Length==17 && motion.ParticleRate==.5f && motion.SceneAlpha==255 && motion.SelectionAlpha==128 &&
    motion.TutorialScale==1.1f && motion.TutorialAlpha==64 && motion.DialogueAlpha==32,"continuous Hero presentation round trip");
Reject(()=>Protocol.ReadHeroMotion(new NetDataReader(motionBytes[..^1])),"truncated Hero motion");
Reject(()=>Protocol.ReadHeroMotion(new NetDataReader(motionBytes.Concat(new byte[]{0}).ToArray())),"extra Hero motion data");
writer.Reset();Protocol.WritePause(writer,42,true);
Check(Protocol.ReadPause(new NetDataReader(writer.CopyData()),true)==(42u,true,false),"pause request is scoped to epoch");
writer.Reset();Protocol.WritePause(writer,42,false,true);
Check(Protocol.ReadPause(new NetDataReader(writer.CopyData()),false)==(42u,false,true),"authoritative rejection clears pause");
Reject(()=>Protocol.ReadPause(new NetDataReader(writer.CopyData()),true),"guest cannot send a rejection");
Reject(()=>Protocol.ReadPause(new NetDataReader(writer.CopyData()[..4]),false),"truncated pause");
Reject(()=>Protocol.ReadPause(new NetDataReader(writer.CopyData().Concat(new byte[]{0}).ToArray()),false),"overlong pause");
writer.Reset();writer.Put((byte)1);Protocol.WriteEdge(writer,12,32,sample,1f);
var edges=writer.CopyData();var edgeReader=new NetDataReader(edges);
Check(Protocol.ReadEdgeCount(edgeReader,Protocol.RedundantEdges,true)==1 && Protocol.ReadEdge(edgeReader).Equals((12u,(ushort)32,sample,1f)),"redundant edges reuse the reliable wire format");
Reject(()=>Protocol.ReadEdgeCount(new NetDataReader(edges[..^1]),Protocol.RedundantEdges,true),"truncated redundant edges");
edges[0]=9;
Reject(()=>Protocol.ReadEdgeCount(new NetDataReader(edges),Protocol.RedundantEdges,true),"oversized redundant edges");
edges[5]=48;
Reject(()=>Protocol.ReadEdge(new NetDataReader(edges[1..])),"multiple actions in one edge");
// Drop the first input datagram and leave the reliable copy unprocessed until after
// the next datagram. That datagram must contain just the newest continuous sample
// and the full contiguous prefix of unacknowledged actions from the lost one.
const uint inputEpoch=42;
var pendingEdges=new InputSample[Protocol.RedundantEdges];
for(var i=0;i<pendingEdges.Length;i++)
    pendingEdges[i]=new InputSample((uint)i+1,(ushort)(i%2==0?32:0),0,0,0,0,0,0,0,0);
var latest=new InputSample(11,2,16384,0,0,0,0,0,1,2);
byte[] InputPacket(InputSample continuous,int edgeCount)
{
    writer.Reset();Protocol.WriteLatestInput(writer,inputEpoch,continuous,2f,new uint[]{0,8,0,0,0});writer.Put((byte)edgeCount);
    for(var i=0;i<edgeCount;i++) Protocol.WriteEdge(writer,(uint)i+1,32,pendingEdges[i],1f);
    return writer.CopyData();
}
var lost=InputPacket(new InputSample(10,1,0,0,0,0,0,0,0,0),2);
var recoveredPacket=InputPacket(latest,pendingEdges.Length);
Check(recoveredPacket.Length==7+Protocol.InputSize+Protocol.InputClockAndHoldsSize+Protocol.RedundantEdges*Protocol.InputEdgeSize,"one continuous sample plus all eight redundant edges");
var inputReader=new NetDataReader(recoveredPacket);
Check(inputReader.GetByte()==(byte)Message.Input && inputReader.GetUInt()==inputEpoch &&
    Protocol.ReadInputCount(inputReader)==1 && Protocol.ReadInput(inputReader).Equals(latest),"latest input survives a dropped datagram");
Check(Protocol.Float(inputReader)==2f,"continuous input carries guest monotonic time");
for(var i=0;i<5;i++) Check(inputReader.GetUInt()==(i==1?8u:0u),"continuous hold transition sequence "+i);
int recoveredCount=Protocol.ReadEdgeCount(inputReader,Protocol.RedundantEdges,true);
Check(recoveredCount==Protocol.RedundantEdges,"full redundancy survives the dropped datagram");
uint lastRecovered=0;
for(var i=0;i<recoveredCount;i++)
{
    var (id,edgeChanged,input,sampled)=Protocol.ReadEdge(inputReader);
    Check(id==(uint)i+1 && edgeChanged==32 && input.Equals(pendingEdges[i]) && sampled==1f && Protocol.ShouldApplyEdge(id,lastRecovered,true),
        "lost action recovered in press/release order "+i);
    lastRecovered=id;
}
Check(!Protocol.ShouldApplyEdge(2,0,true) && Protocol.ShouldApplyEdge(2,0,false),"redundant gaps wait for the reliable stream");
inputReader=new NetDataReader(lost);
inputReader.SkipBytes(5);
Check(Protocol.ReadInputCount(inputReader)==1 && !Protocol.Newer(Protocol.ReadInput(inputReader).Sequence,latest.Sequence),
    "late arrival cannot replace the latest continuous sample");
inputReader.SkipBytes(Protocol.InputClockAndHoldsSize);
int lateCount=Protocol.ReadEdgeCount(inputReader,Protocol.RedundantEdges,true);
for(var i=0;i<lateCount;i++)
{
    var (id,_,_,_)=Protocol.ReadEdge(inputReader);
    Check(!Protocol.ShouldApplyEdge(id,lastRecovered,true) && !Protocol.ShouldApplyEdge(id,lastRecovered,false),
        "late redundant and reliable copies cannot replay an action "+i);
}
for(byte count=2;count<=3;count++)
{
    writer.Reset();writer.Put(count);
    for(var i=0;i<count;i++) Protocol.WriteInput(writer,pendingEdges[i]);
    writer.Put(2f);for(var i=0;i<5;i++) writer.Put(0u);
    writer.Put((byte)0);
    var legacy=new NetDataReader(writer.CopyData());
    Check(Protocol.ReadInputCount(legacy)==count,"accept legacy continuous sample count "+count);
    for(var i=0;i<count;i++) Check(Protocol.ReadInput(legacy).Equals(pendingEdges[i]),"decode legacy input sample "+i);
    legacy.SkipBytes(Protocol.InputClockAndHoldsSize);
    Check(Protocol.ReadEdgeCount(legacy,Protocol.RedundantEdges,true)==0,"legacy input allows an empty edge batch");
}
Reject(()=>Protocol.ReadInputCount(new NetDataReader(new byte[]{0,0})),"missing continuous sample");
var tooManyInputs=new byte[2+4*Protocol.InputSize];tooManyInputs[0]=4;
Reject(()=>Protocol.ReadInputCount(new NetDataReader(tooManyInputs)),"overlong continuous sample batch");
Reject(()=>Protocol.ReadInputCount(new NetDataReader(recoveredPacket[5..(6+Protocol.InputSize)])),"missing edge count after continuous sample");
Check(Math.Abs(Protocol.NextTick(1f,1.019f,.016f)-1.032f)<.00001f,"snapshot schedule skips slots without drifting");
writer.Reset();writer.Put(4003);writer.Put(42);
Check(Protocol.ReadCampTarget(new NetDataReader(writer.CopyData()))==(4003,42),"protocol 20 guest elevator and native prompt");
Reject(()=>Protocol.ReadCampTarget(new NetDataReader(writer.CopyData()[..7])),"truncated camp interaction");
writer.Reset();writer.Put(-1);writer.Put(-1);
Check(Protocol.ReadCampTarget(new NetDataReader(writer.CopyData()))==(-1,-1),"protocol 20 empty guest interaction");
writer.Reset();writer.Put(-1);writer.Put(42);
Reject(()=>Protocol.ReadCampTarget(new NetDataReader(writer.CopyData())),"camp prompt requires a target");
var spriteBatch=new (ushort Index,string Name)[Protocol.EnvironmentSpriteBatchLimit];
var spriteEntries=new (ushort Index,string Name)[]{(1,""),(8,"勇者"),(648,"camp")};
writer.Reset();Protocol.WriteEnvironmentSprites(writer,17,42,1.5f,spriteEntries,spriteEntries.Length);
var spritePacket=writer.CopyData();
var spriteHeader=Protocol.ReadEnvironmentSprites(new NetDataReader(spritePacket),spriteBatch);
Check(spriteHeader==(17u,42u,1.5f,3) && spriteEntries.SequenceEqual(spriteBatch.Take(3)),"environment sprite batch round trip");
Check(spritePacket.Length==Protocol.EnvironmentSpriteHeaderSize+spriteEntries.Sum(e=>Protocol.EnvironmentSpriteSize(e.Name)),"UTF-8 sprite batch size");
for(var n=0;n<spritePacket.Length;n++)
    Reject(()=>Protocol.ReadEnvironmentSprites(new NetDataReader(spritePacket[..n]),spriteBatch),"truncated environment sprite batch "+n);
Reject(()=>Protocol.ReadEnvironmentSprites(new NetDataReader(spritePacket.Concat(new byte[]{0}).ToArray()),spriteBatch),"extra environment sprite bytes");
Reject(()=>Protocol.ReadEnvironmentSprites(new NetDataReader(new byte[Protocol.MaxDatagram]),spriteBatch),"environment sprites above MTU");
foreach(var count in new[]{0,Protocol.EnvironmentSpriteBatchLimit+1})
{
    writer.Reset();writer.Put(17u);writer.Put(42u);writer.Put(1.5f);writer.Put((ushort)count);
    Reject(()=>Protocol.ReadEnvironmentSprites(new NetDataReader(writer.CopyData()),spriteBatch),"invalid environment sprite count "+count);
}
foreach(var entry in new[]{(Index:(ushort)1,Name:"duplicate"),(Index:(ushort)0,Name:"descending"),(Index:(ushort)2,Name:new string('x',129))})
{
    writer.Reset();Protocol.WriteEnvironmentSprites(writer,17,42,1.5f,new[]{spriteEntries[0],entry},2);
    Reject(()=>Protocol.ReadEnvironmentSprites(new NetDataReader(writer.CopyData()),spriteBatch),"invalid environment sprite entry "+entry.Index);
}
var maxSpriteBatch=Enumerable.Range(0,Protocol.EnvironmentSpriteBatchLimit).Select(i=>((ushort)i,"x")).ToArray();
writer.Reset();Protocol.WriteEnvironmentSprites(writer,17,42,1.5f,maxSpriteBatch,maxSpriteBatch.Length);
Check(Protocol.ReadEnvironmentSprites(new NetDataReader(writer.CopyData()),spriteBatch).Count==maxSpriteBatch.Length && maxSpriteBatch.SequenceEqual(spriteBatch),"maximum environment sprite entry count");
var basis=new SnapshotPose {Qw=1,ScaleX=1,ScaleY=1,ScaleZ=1,Color=uint.MaxValue};
var changed=new SnapshotPose {X=-3.25f,Y=8,Z=-.2f,Qy=.7071068f,Qw=.7071068f,Flags=31,AnimationTime=12.5f,AnimationId=3,ScaleX=-.5f,ScaleY=2,ScaleZ=1,Color=0x804020ff};
writer.Reset();Protocol.WritePose(writer,changed,basis);var poseBytes=writer.CopyData();
Check(poseBytes.Length<55,"bounded variable pose size");
var pose=Protocol.ReadPose(new NetDataReader(poseBytes),basis);
Check(pose.X==-3.25f && pose.Flags==31 && Math.Abs(pose.Qy-.7071068f)<.00004f && pose.AnimationId==3 && pose.AnimationTime==12.5f && pose.ScaleX==-.5f && pose.Color==0x804020ff,"sparse absolute pose round trip");
for(var n=0;n<poseBytes.Length;n++) {var part=new byte[n];Array.Copy(poseBytes,part,n);Reject(()=>Protocol.ReadPose(new NetDataReader(part),basis),"truncated sparse pose "+n);}
writer.Reset();var moved=basis;moved.X=7;moved.Y=-4;Protocol.WritePose(writer,moved,basis);
Check(writer.Length==10,"ordinary projectile numeric pose is 10 bytes");
pose=Protocol.ReadPose(new NetDataReader(writer.CopyData()),basis);
Check(pose.X==7 && pose.Z==basis.Z && pose.ScaleY==1 && pose.Color==uint.MaxValue,"packet loss needs no previous numeric state");
var badPose=writer.CopyData();badPose[1]=128;Reject(()=>Protocol.ReadPose(new NetDataReader(badPose),basis),"unknown sparse flags");
foreach(var degrees in new[]{-180,-179,-45,45,179,180,245,359})
{
    writer.Reset();var planar=basis;var half=degrees*Math.PI/360;
    planar.Qz=(float)Math.Sin(half);planar.Qw=(float)Math.Cos(half);
    Protocol.WritePose(writer,planar,basis);
    var encoded=writer.CopyData();var decoded=Protocol.ReadPose(new NetDataReader(encoded),basis);
    var recovered=Math.Atan2(decoded.Qz,decoded.Qw);
    var error=Math.Abs(Math.IEEERemainder((recovered-half)*360/Math.PI,360));
    Check(encoded.Length==12 && error<.0028,"16-bit planar rotation accuracy "+degrees);
    Reject(()=>Protocol.ReadPose(new NetDataReader(encoded[..^1]),basis),"truncated planar rotation "+degrees);
}
foreach(byte particles in new byte[]{0,1,3,7,15,19,23})
{
    writer.Reset();var particlePose=basis;particlePose.Particles=particles;Protocol.WritePose(writer,particlePose,basis);
    Check(Protocol.ReadPose(new NetDataReader(writer.CopyData()),basis).Particles==particles,"absolute particle lifecycle "+particles);
}
writer.Reset();Protocol.WriteSpawnNode(writer,basis,"");var bareSpawn=writer.CopyData();
var spawn=Protocol.ReadSpawnNode(new NetDataReader(bareSpawn));
Check(bareSpawn.Length==11 && spawn.Pose.Equals(basis) && spawn.Sprite=="","default spawn node omits scale, rotation, color, particle state and sprite name");
var withParticles=changed;withParticles.Particles=23;
writer.Reset();Protocol.WriteSpawnNode(writer,withParticles,"冰晶");var spawnBytes=writer.CopyData();
spawn=Protocol.ReadSpawnNode(new NetDataReader(spawnBytes));
Check(spawn.Sprite=="冰晶" && spawn.Pose.AnimationId==3 && spawn.Pose.ScaleY==2 && spawn.Pose.Particles==23 &&
    spawn.Pose.Flags==31 && spawn.Pose.Color==changed.Color && spawn.Pose.X==changed.X,"nondefault spawn node preserves render state");
for(var n=0;n<spawnBytes.Length;n++) Reject(()=>Protocol.ReadSpawnNode(new NetDataReader(spawnBytes[..n])),"truncated spawn node "+n);
badPose=(byte[])spawnBytes.Clone();Array.Clear(badPose,14,8);Reject(()=>Protocol.ReadSpawnNode(new NetDataReader(badPose)),"zero spawn quaternion");
bareSpawn[^1]=2;Reject(()=>Protocol.ReadSpawnNode(new NetDataReader(bareSpawn)),"invalid spawn sprite marker");
writer.Reset();
for(int i=0;i<20;i++) Protocol.WriteSpawnNode(writer,basis,"ice");
Check(writer.Length==320 && writer.Length+128<reliableMtu,"20 common spawn nodes fit a reliable datagram with descriptor room");
writer.Reset();Protocol.WriteSnapshotHeader(writer,7,51,100,3.25f,true,true);
for(int i=0;i<13;i++) writer.Put(i+1f);
var firstFragment=writer.CopyData();
writer.Reset();Protocol.WriteSnapshotHeader(writer,7,51,101,3.25f,true,false);
writer.Put(99u);writer.Put((ushort)1);writer.Put((ushort)0);
Protocol.WritePose(writer,moved,basis);var nextFragment=writer.CopyData();
var nextRead=new NetDataReader(nextFragment);
Check(Protocol.ReadSnapshotHeader(nextRead)==(7u,51u,101u,3.25f,true,false) && nextRead.Position==Protocol.SnapshotHeaderSize &&
    nextRead.GetUInt()==99 && nextRead.GetUShort()==1 && nextRead.GetUShort()==0 && Protocol.ReadPose(nextRead,basis).X==7 && nextRead.EndOfData,
    "continuation is independently decodable when camera packet is lost");
var firstRead=new NetDataReader(firstFragment);
Check(firstFragment.Length==Protocol.SnapshotHeaderSize+52 && Protocol.ReadSnapshotHeader(firstRead)==(7u,51u,100u,3.25f,true,true) &&
    Enumerable.Range(1,13).All(value=>Protocol.Float(firstRead)==value) && firstRead.EndOfData,
    "first fragment updates camera and both anchors even when continuations are lost");
Reject(()=>Protocol.ReadSnapshotHeader(new NetDataReader(firstFragment[..^1])),"truncated critical camera body");
Reject(()=>Protocol.ReadSnapshotHeader(new NetDataReader(nextFragment[..16])),"truncated short header");
nextFragment[16]=2;Reject(()=>Protocol.ReadSnapshotHeader(new NetDataReader(nextFragment)),"ordinary snapshot cannot carry a camera header");
nextFragment[16]=4;Reject(()=>Protocol.ReadSnapshotHeader(new NetDataReader(nextFragment)),"unknown snapshot flags");
writer.Reset();writer.Put(float.NaN);Reject(()=>Protocol.Float(new NetDataReader(writer.CopyData())),"nonfinite state");
writer.Reset();writer.Put(1000001f);Reject(()=>Protocol.Float(new NetDataReader(writer.CopyData())),"out of range state");
var timing=new NetworkTiming();var previousTime=float.NegativeInfinity;
foreach(byte phase in new byte[]{0,1,3,4,7,8,15,16,17,20,31})
{
    writer.Reset();Protocol.WriteBeam(writer,new BeamState{Pose=basis,Phase=phase,HitX=-3,HitY=17,HitZ=0});var beamBytes=writer.CopyData();
    var beam=Protocol.ReadBeam(new NetDataReader(beamBytes));
    Check(beam.Phase==phase && ((phase&4)==0 || beam.HitX==-3 && beam.HitY==17),"absolute beam lifecycle and hit point "+phase);
    Check(beamBytes.Length==((phase&4)==0?10:18),"compact default or planar hit beam size "+phase);
    for(var n=0;n<beamBytes.Length;n++) {var part=new byte[n];Array.Copy(beamBytes,part,n);Reject(()=>Protocol.ReadBeam(new NetDataReader(part)),"truncated beam "+n);}
}
var beamPose=basis;beamPose.X=27.8142f;beamPose.Z=-.375f;beamPose.Qz=.7071068f;beamPose.Qw=.7071068f;
beamPose.ScaleX=12.125f;beamPose.Flags=16;
writer.Reset();Protocol.WriteBeam(writer,new BeamState {Pose=beamPose,Phase=29,HitX=-2,HitY=1.25f,HitZ=.625f});
var fullBeam=writer.CopyData();var decodedBeam=Protocol.ReadBeam(new NetDataReader(fullBeam));
Check(fullBeam.Length==32 && decodedBeam.Phase==29 && decodedBeam.Pose.Flags==16 && decodedBeam.Pose.X==beamPose.X &&
    decodedBeam.Pose.Z==beamPose.Z && decodedBeam.Pose.ScaleX==12.125f && decodedBeam.Pose.ScaleY==1 &&
    Math.Abs(decodedBeam.Pose.Qz-beamPose.Qz)<.00004f && decodedBeam.HitY==1.25f && decodedBeam.HitZ==.625f,
    "beam preserves P2 attachment, planar angle, length and world hit point");
writer.Reset();Protocol.WriteBeam(writer,new BeamState {Pose=changed,Phase=0});
decodedBeam=Protocol.ReadBeam(new NetDataReader(writer));
Check(Math.Abs(decodedBeam.Pose.Qy-changed.Qy)<.00004f && decodedBeam.Pose.ScaleX==-.5f && decodedBeam.Pose.ScaleY==2,
    "nonplanar beam preserves facing and signed scales");
var invalidBeam=writer.CopyData();invalidBeam[1]|=0x80;
Reject(()=>Protocol.ReadBeam(new NetDataReader(invalidBeam)),"reserved beam flag");
invalidBeam=writer.CopyData();invalidBeam[1]|=0x10;
Reject(()=>Protocol.ReadBeam(new NetDataReader(invalidBeam)),"beam hit depth without a hit");
invalidBeam=writer.CopyData();invalidBeam[0]|=0x80;
Reject(()=>Protocol.ReadBeam(new NetDataReader(invalidBeam)),"invalid beam rotation encoding");
for(var n=1;n<=2000;n++)
{
    if(n%100==0) continue;
    timing.ObservePacket((uint)n);var local=n/30f+(n%3==0?.02f:0);timing.ObserveClock(n/30f,local,100);timing.Advance(local);
    Check(timing.RenderTime>=previousTime,"monotonic render clock "+n);previousTime=timing.RenderTime;
}
Check(timing.BufferSeconds>=.09f && timing.BufferSeconds<=.18f,"adaptive buffer expands with jitter");
Check(timing.EstimatedLoss>.8 && timing.EstimatedLoss<1.2,"loss estimate accounts for finalized receive window");
Check(timing.MaxGapSeconds>0,"arrival gap measured");
var playbackClock=new NetworkTiming();playbackClock.ObserveClock(10,0,100);playbackClock.Advance(0);
Check(Math.Abs(playbackClock.RenderTime-(10-2f/60))<.00001f,"first clock sample does not advance by the loading frame");
var lastClock=playbackClock.RenderTime;
for(var n=1;n<=400;n++)
{
    var local=n*.005f;
    // Include a 200 ms arrival interruption, reordering and an RTT step.
    if(n<60 || n>100) playbackClock.ObserveClock(10+local,local,n<180?100:300);
    if(n==110) playbackClock.ObserveClock(10.1f,local,100);
    playbackClock.Advance(local);
    Check(playbackClock.RenderTime>=lastClock && playbackClock.RenderTime-lastClock<=.00726f,"bounded monotonic clock catch-up "+n);lastClock=playbackClock.RenderTime;
}
Check(Math.Abs(playbackClock.HostNow(2f)-12.15f)<.005f,"clock converges after RTT step");
var loopback=new NetworkTiming();
for(var n=0;n<120;n++)
{
    var time=n/60f;
    loopback.ObserveClock(4+time,time,0);loopback.Advance(time);
}
Check(loopback.BufferSeconds>=.030f && loopback.BufferSeconds<.040f,"steady 60 Hz loopback uses a 30–40 ms buffer");

foreach(var (up,down) in new[]{(.05f,.05f),(.02f,.10f),(.10f,.02f)})
{
    var remote=new NetworkTiming();
    int starved=0;
    float latestCamera=0;
    int rtt=(int)Math.Round((up+down)*1000);
    for(int n=0;n<1200;n++)
    {
        var now=down+n/120f;
        if(n%2==0)
        {
            latestCamera=20+n/120f;
            remote.ObservePrediction(latestCamera-.004f,now-.004f,rtt);
            remote.ObserveClock(latestCamera,now,rtt);
            remote.ObserveClock(latestCamera,now+.001f,rtt);
        }
        remote.Advance(now);
        if(remote.RenderTime>latestCamera) starved++;
    }
    Check(remote.CameraSamples==600 && remote.PredictionSamples==600 && starved<120 &&
        remote.BufferSeconds<.1f,"camera clock separates early input and interpolates at stable RTT "+rtt);
}
var duplicateClock=new NetworkTiming();
duplicateClock.ObserveClock(10,2,0);
duplicateClock.ObserveClock(10,2.15f,300); // PlayerState or another snapshot fragment for this tick.
duplicateClock.ObserveClock(10.02f,2.02f,0);
Check(duplicateClock.JitterSeconds<.00001f && Math.Abs(duplicateClock.MaxGapSeconds-.02f)<.00001f,
    "same sample time never replaces the first arrival or RTT");
duplicateClock.Reset();
duplicateClock.ObserveClock(1,3,0);
Check(Math.Abs(duplicateClock.HostNow(3)-1)<.00001f && duplicateClock.MaxGapSeconds==0,
    "scene reset accepts an earlier host time and clears arrival history");

var socketClock=new NetworkTiming();
var stopwatchRate=System.Diagnostics.Stopwatch.Frequency;
var socketOrigin=20L*stopwatchRate;
for(var n=0;n<6;n++)
{
    var arrival=NetworkTiming.SocketTime(socketOrigin+(long)(n*.02*stopwatchRate),socketOrigin,5);
    socketClock.ObserveClock(30+n*.02f,arrival,0);
}
socketClock.Advance(5.25f); // All six events were dispatched together after a long Unity frame.
Check(Math.Abs(socketClock.HostNow(5.25f)-30.25f)<.00001f,"socket conversion stays on Unity's monotonic timeline");
Check(socketClock.JitterSeconds<.00001f && Math.Abs(socketClock.MaxGapSeconds-.02f)<.00001f,
    "polling a batch after a long frame does not create arrival jitter");
Check(Math.Abs(socketClock.SnapshotAge-.15f)<.00001f,"long frame still counts toward snapshot age");
var wrapClock=new NetworkTiming();
for(uint n=0;n<520;n++) wrapClock.ObservePacket(unchecked(uint.MaxValue-5+n));
Check(wrapClock.EstimatedLoss==0,"snapshot loss window crosses sequence wrap without false loss");

foreach(var simulated in new[]{false,true})
{
    var serverEvents=new EventBasedNetListener();var clientEvents=new EventBasedNetListener();
    var server=new NetManager(serverEvents) {AutoRecycle=true,EnableStatistics=true};
    var client=new NetManager(clientEvents) {AutoRecycle=true,EnableStatistics=true};
    if(simulated)
    {
        foreach(var manager in new[]{server,client})
        {
            manager.SimulateLatency=true;manager.SimulationMinLatency=50;manager.SimulationMaxLatency=51;
            manager.SimulatePacketLoss=true;manager.SimulationPacketLossChance=1;
        }
    }
    NetPeer serverPeer=null,clientPeer=null;
    uint received=0;var hasReceived=false;var reliableResult=false;
    var inputStamped=false;var reliableStamped=false;
    var sentAt=new Dictionary<uint,long>();var roundTrips=new List<double>();var elapsed=Stopwatch.StartNew();
    string key=Protocol.Key(Protocol.Version,"game","mod");
    var listenerKey=key;
    serverEvents.ConnectionRequestEvent+=r=>r.AcceptIfKey(listenerKey);
    serverEvents.PeerConnectedEvent+=p=>serverPeer=p;
    clientEvents.PeerConnectedEvent+=p=>clientPeer=p;
    serverEvents.NetworkReceiveEvent+=(peer,reader,channel,method)=>{
        var value=Protocol.ReadInput(reader);
        inputStamped=reader.SocketReceiveTimestamp>0 && reader.SocketReceiveTimestamp<=reader.ReceiveEventTimestamp &&
            reader.ReceiveEventTimestamp<=Stopwatch.GetTimestamp();
        if(!hasReceived || Protocol.Newer(value.Sequence,received)) {received=value.Sequence;hasReceived=true;}
        var echo=new NetDataWriter();Protocol.WriteInput(echo,value);peer.Send(echo,DeliveryMethod.Unreliable);
    };
    clientEvents.NetworkReceiveEvent+=(peer,reader,channel,method)=>{
        if(reader.AvailableBytes==Protocol.InputSize)
        {
            var echo=Protocol.ReadInput(reader);
            roundTrips.Add(elapsed.ElapsedMilliseconds-sentAt[echo.Sequence]);
        }
        else
        {
            reliableResult=Protocol.ReadString(reader,32)=="scene-result";
            reliableStamped=reader.SocketReceiveTimestamp>0 && reader.SocketReceiveTimestamp<=reader.ReceiveEventTimestamp &&
                reader.ReceiveEventTimestamp<=Stopwatch.GetTimestamp();
        }
    };
    Check(server.Start(0) && client.Start(),"start UDP");
    if (!simulated)
    {
        var oldKey=Protocol.Key(28,"game","mod");
        DisconnectReason? rejected=null;
        clientEvents.PeerDisconnectedEvent+=(p,info)=>rejected=info.Reason;
        foreach(var (hostKey,guestKey,versions) in new[]{(key,oldKey,"29 host / 28 guest"),(oldKey,key,"28 host / 29 guest")})
        {
            listenerKey=hostKey;rejected=null;
            client.Connect("127.0.0.1",server.LocalPort,guestKey);
            var limit=Stopwatch.StartNew();
            while (rejected==null && limit.ElapsedMilliseconds<5000) {server.PollEvents();client.PollEvents();Thread.Sleep(5);}
            Check(rejected==DisconnectReason.ConnectionRejected && serverPeer==null && clientPeer==null,
                versions+" explicitly rejected before identity exchange");
        }
        listenerKey=key;
    }
    client.Connect("127.0.0.1",server.LocalPort,key);
    var clock=Stopwatch.StartNew();
    while((serverPeer==null || clientPeer==null) && clock.ElapsedMilliseconds<8000) {server.PollEvents();client.PollEvents();Thread.Sleep(5);}
    Check(serverPeer!=null && clientPeer!=null,"29 host / 29 guest connect UDP "+simulated);
    for(uint i=1;i<=120;i++)
    {
        writer.Reset();Protocol.WriteInput(writer,new InputSample(i,64,0,0,0,0,32767,0,0,0));
        sentAt[i]=elapsed.ElapsedMilliseconds;clientPeer.Send(writer,DeliveryMethod.Unreliable);
        server.PollEvents();client.PollEvents();Thread.Sleep(17);
    }
    writer.Reset();writer.Put("scene-result");serverPeer.Send(writer,DeliveryMethod.ReliableOrdered);
    clock.Restart();
    while(clock.ElapsedMilliseconds<2500 && (!reliableResult || received<115)) {server.PollEvents();client.PollEvents();Thread.Sleep(5);}
    Check(received>=115,"current input recovered under latency/loss "+simulated);
    Check(reliableResult,"reliable scene result "+simulated);
    Check(inputStamped && reliableStamped,"receive clock order for input and reliable merged data "+simulated);
    Check(roundTrips.Count>100,"input echo recovery "+simulated);
    var average=roundTrips.Average();
    if(simulated) Check(average>=90 && average<500,"measured simulated RTT");
    Console.WriteLine("UDP "+(simulated?"simulated 1% loss":"loopback")+": last input="+received+", measured input echo RTT="+average.ToString("F1")+"ms, samples="+roundTrips.Count);
    client.Stop();server.Stop();
}
// Exercise the protocol routes on the transport while a received scene waits for disk.
{
    var serverEvents=new EventBasedNetListener();var clientEvents=new EventBasedNetListener();
    var server=new NetManager(serverEvents){ChannelsCount=Protocol.ChannelsCount,AutoRecycle=true,UpdateTime=2};
    var client=new NetManager(clientEvents){ChannelsCount=Protocol.ChannelsCount,AutoRecycle=true,UpdateTime=2};
    NetPeer serverPeer=null,clientPeer=null;
    serverEvents.ConnectionRequestEvent+=request=>request.AcceptIfKey("protocol-23-streams");
    serverEvents.PeerConnectedEvent+=peer=>serverPeer=peer;
    clientEvents.PeerConnectedEvent+=peer=>clientPeer=peer;
    int history=0,durable=40,waiting=0;bool pause=false,action=false,ack=false;
    clientEvents.NetworkReceiveEvent+=(_,reader,channel,method)=>{
        var type=(Message)reader.GetByte();
        Check(Protocol.ValidDelivery(type,channel,method),"loopback stream "+type);
        switch(type)
        {
            case Message.HeroScene:
                int required=Protocol.ReadRequiredRevision(reader);
                if(Protocol.WaitForRevision(type,required,durable,false)) waiting=required;
                break;
            case Message.Pause: pause=Protocol.ReadPause(reader,false).Rejected;break;
            case Message.Action: action=true;break;
            case Message.InputAck: ack=true;break;
            case Message.PairRecord:
                Check(Protocol.ReadPairChunk(reader,0),"loopback history record boundary");history++;
                break;
        }
    };
    Check(server.Start(IPAddress.Loopback,IPAddress.IPv6Loopback,0) && client.Start(IPAddress.Loopback,IPAddress.IPv6Loopback,0),"start five-channel loopback");
    client.Connect("127.0.0.1",server.LocalPort,"protocol-23-streams");
    var clock=Stopwatch.StartNew();
    while((serverPeer==null || clientPeer==null) && clock.ElapsedMilliseconds<5000) {server.PollEvents();client.PollEvents();Thread.Sleep(2);}
    Check(serverPeer!=null && clientPeer!=null,"connect five-channel loopback");
    void SendStream(Message type,Action<NetDataWriter> body)
    {
        writer.Reset();writer.Put((byte)type);body?.Invoke(writer);
        serverPeer.Send(writer,Protocol.ReliableChannel(type),DeliveryMethod.ReliableOrdered);
    }
    SendStream(Message.HeroScene,w=>w.Put(41));
    SendStream(Message.Pause,w=>Protocol.WritePause(w,7,false,true));
    SendStream(Message.Action,null);SendStream(Message.InputAck,null);
    var record=new byte[998];
    int sentHistory=0,peakBurst=0;
    clock.Restart();
    while((history<40 || !pause || !action || !ack || waiting==0) && clock.ElapsedMilliseconds<5000)
    {
        var stats=serverPeer.GetReliableQueueCounts(Protocol.PairChannel,true);
        int packets=Math.Min(40-sentHistory,Protocol.PairFrameBudget(stats.InFlight,stats.Queued,1000)/1000);
        peakBurst=Math.Max(peakBurst,packets);
        for(int i=0;i<packets;i++) SendStream(Message.PairRecord,w=>{w.Put(true);w.Put(record);});
        sentHistory+=packets;
        server.PollEvents();client.PollEvents();Thread.Sleep(3);
    }
    Check(peakBurst>0 && peakBurst<=4,"loopback history frame quota");
    Check(pause && action && ack && history==40 && waiting==41 && durable==40,"pause rejection and input ACK arrive while scene revision is held");
    durable=41;
    Check(!Protocol.WaitForRevision(Message.HeroScene,waiting,durable,false),"queued scene can release after disk revision catches up");
    var drained=SpinWait.SpinUntil(()=>serverPeer.GetReliableQueueCounts(Protocol.PairChannel,true)==(0,0),1000);
    Check(drained && serverPeer.GetReliableQueueStats(Protocol.PairChannel,true).InFlight==0,
        "C01 acknowledged history leaves both queue and window empty");
    client.Stop();server.Stop();
}
// Model a UDP tunnel with a different public port and a single translated source endpoint.
{
    using var relay=new UdpClient(new IPEndPoint(IPAddress.Loopback,0));
    var serverEvents=new EventBasedNetListener();var clientEvents=new EventBasedNetListener();
    var server=new NetManager(serverEvents){AutoRecycle=true,ChannelsCount=3};var client=new NetManager(clientEvents){AutoRecycle=true,ChannelsCount=3};
    var forwarded=false;var replied=false;var connected=false;
    var observedWindow=false;NetPeer forwardingPeer=null;
    IPEndPoint clientAddress=null;
    serverEvents.ConnectionRequestEvent+=r=>r.AcceptIfKey("udp-forward-test");
    clientEvents.PeerConnectedEvent+=peer=>{
        connected=true;forwardingPeer=peer;
        Check(peer.GetReliableQueueCounts(2,true)==(0,0),"C01 unused channel has no pending packets");
        var request=new NetDataWriter();request.Put("forward-check");peer.Send(request,2,DeliveryMethod.ReliableOrdered);
    };
    serverEvents.NetworkReceiveEvent+=(peer,data,channel,delivery)=>{
        forwarded=Protocol.ReadString(data,32)=="forward-check";
        var reply=new NetDataWriter();reply.Put("forward-reply");peer.Send(reply,DeliveryMethod.ReliableOrdered);
    };
    clientEvents.NetworkReceiveEvent+=(peer,data,channel,delivery)=>replied=Protocol.ReadString(data,32)=="forward-reply";
    Check(server.Start(0) && client.Start(),"start UDP forwarding endpoints");
    var externalPort=((IPEndPoint)relay.Client.LocalEndPoint).Port;
    client.Connect("127.0.0.1",externalPort,"udp-forward-test");
    var deadline=Stopwatch.StartNew();
    while(!replied && deadline.ElapsedMilliseconds<8000)
    {
        while(relay.Available>0)
        {
            var sender=new IPEndPoint(IPAddress.Any,0);var payload=relay.Receive(ref sender);
            if(sender.Port==server.LocalPort)
            {
                if(clientAddress!=null) relay.Send(payload,payload.Length,clientAddress);
            }
            else
            {
                clientAddress=sender;
                // Check before the datagram reaches the server and can be acknowledged.
                if(forwardingPeer!=null && !forwarded)
                {
                    var stats=forwardingPeer.GetReliableQueueStats(2,true);
                    if(stats.InFlight==1) Check(forwardingPeer.GetReliableQueueCounts(2,true)==(1,0),
                        "C01 send-window count includes the unacknowledged packet");
                    observedWindow|=stats.InFlight==1 && stats.Queued==0 && stats.OldestUnacknowledgedMs>=0;
                }
                relay.Send(payload,payload.Length,new IPEndPoint(IPAddress.Loopback,server.LocalPort));
            }
        }
        server.PollEvents();client.PollEvents();Thread.Sleep(5);
    }
    client.Stop();server.Stop();
    Check(connected,"handshake through translated UDP endpoint");
    Check(observedWindow,"channel 2 counts the sent packet before the relay delivers it");
    Check(forwarded && replied && externalPort!=server.LocalPort,"bidirectional reliable payload through different UDP ports");
    Console.WriteLine("UDP relay: handshake and reliable request/reply passed through different ports");
}
// Verify host direct-leave final pair sync under simulated latency/loss, plus timeout + reconnect recovery.
foreach(var dropExitAck in new[]{false,true})
{
    var dir=Directory.CreateTempSubdirectory("thoifnet-exit-sync-");
    try
    {
        var hostDir=dir.CreateSubdirectory("host").FullName;
        var guestDir=dir.CreateSubdirectory("guest").FullName;
        var hostId="0123456789abcdef0123456789abcdef";
        var guestId="fedcba9876543210fedcba9876543210";
        var hostStore=new HeroPairStore(hostDir,hostId,guestId);
        var guestStore=new HeroPairStore(guestDir,guestId,hostId);
        var runId=dropExitAck?"11111111111111111111111111111111":"22222222222222222222222222222222";
        var players=new[]{new HeroMeta {Coins=20},new HeroMeta {Coins=20}};
        hostStore.Begin(runId,hostId,players);
        hostStore.PendingWrite.GetAwaiter().GetResult();
        guestStore.Adopt(0,hostStore.Lines.ToArray(),hostStore.Head);
        guestStore.PendingWrite.GetAwaiter().GetResult();
        Check(guestStore.Current?.Open!=null && guestStore.Head==hostStore.Head,"pre-leave stores aligned");

        hostStore.Finish(runId);
        hostStore.PendingWrite.GetAwaiter().GetResult();
        Check(hostStore.Lines.Count==2 && hostStore.Current?.Final!=null,"host persisted final settlement locally");

        var hostEvents=new EventBasedNetListener();var guestEvents=new EventBasedNetListener();
        var hostNet=new NetManager(hostEvents){AutoRecycle=true,ChannelsCount=Protocol.ChannelsCount,UpdateTime=2,SimulateLatency=true,SimulationMinLatency=45,SimulationMaxLatency=75,SimulatePacketLoss=true,SimulationPacketLossChance=3};
        var guestNet=new NetManager(guestEvents){AutoRecycle=true,ChannelsCount=Protocol.ChannelsCount,UpdateTime=2,SimulateLatency=true,SimulationMinLatency=45,SimulationMaxLatency=75,SimulatePacketLoss=true,SimulationPacketLossChance=3};
        NetPeer hostPeer=null,guestPeer=null;
        bool hostAcked=false,guestLeft=false,guestSawFinalBeforeLeave=false;
        var guestRecv=new List<string>();
        var chunkBuf=new MemoryStream();
        hostEvents.ConnectionRequestEvent+=r=>r.AcceptIfKey("exit-sync-test");
        hostEvents.PeerConnectedEvent+=p=>hostPeer=p;
        guestEvents.PeerConnectedEvent+=p=>guestPeer=p;
        hostEvents.NetworkReceiveEvent+=(p,r,ch,m)=>{
            var t=(Message)r.GetByte();
            if(t==Message.PairAck && ch==Protocol.PairChannel && m==DeliveryMethod.ReliableOrdered)
            {
                int rev=r.GetInt();string h=Protocol.ReadString(r,64);
                if(rev==hostStore.Lines.Count && h==hostStore.Head) hostAcked=true;
            }
        };
        guestEvents.NetworkReceiveEvent+=(p,r,ch,m)=>{
            var t=(Message)r.GetByte();
            if(t==Message.PairRecord && ch==Protocol.PairChannel)
            {
                bool last=Protocol.ReadPairChunk(r,(int)chunkBuf.Length);
                chunkBuf.Write(r.GetRemainingBytesSpan());
                if(last) {guestRecv.Add(System.Text.Encoding.UTF8.GetString(chunkBuf.GetBuffer(),0,(int)chunkBuf.Length));chunkBuf.SetLength(0);}
            }
            else if(t==Message.PairEnd && ch==Protocol.PairChannel)
            {
                int start=r.GetInt(),end=r.GetInt();string digest=Protocol.ReadString(r,64);bool more=r.GetByte()==1;
                if(!more && end==hostStore.Lines.Count)
                {
                    guestStore.Adopt(start,guestRecv,digest);
                    guestStore.PendingWrite.GetAwaiter().GetResult();
                    guestRecv.Clear();
                    if(!dropExitAck)
                    {
                        var aw=new NetDataWriter();aw.Put((byte)Message.PairAck);aw.Put(guestStore.Lines.Count);aw.Put(guestStore.Head);
                        p.Send(aw,Protocol.PairChannel,DeliveryMethod.ReliableOrdered);
                        guestNet.TriggerUpdate();
                    }
                }
            }
            else if(t==Message.Leave && ch==Protocol.ControlChannel)
            {
                guestSawFinalBeforeLeave=guestStore.Current?.Final!=null && guestStore.Head==hostStore.Head;
                guestLeft=true;
            }
        };
        Check(hostNet.Start(IPAddress.Loopback,IPAddress.IPv6Loopback,0) && guestNet.Start(IPAddress.Loopback,IPAddress.IPv6Loopback,0),"start exit-sync UDP");
        guestNet.Connect("127.0.0.1",hostNet.LocalPort,"exit-sync-test");
        var sw=Stopwatch.StartNew();
        while((hostPeer==null || guestPeer==null) && sw.ElapsedMilliseconds<5000) {hostNet.PollEvents();guestNet.PollEvents();Thread.Sleep(2);}
        Check(hostPeer!=null && guestPeer!=null,"connected exit-sync peers");

        var payload=System.Text.Encoding.UTF8.GetBytes(hostStore.Lines[1]);
        for(int off=0;off<payload.Length;off+=998)
        {
            int len=Math.Min(998,payload.Length-off);
            var wRec=new NetDataWriter();wRec.Put((byte)Message.PairRecord);wRec.Put(off+len==payload.Length);wRec.Put(payload,off,len);
            hostPeer.Send(wRec,Protocol.PairChannel,DeliveryMethod.ReliableOrdered);
        }
        var wEnd=new NetDataWriter();wEnd.Put((byte)Message.PairEnd);wEnd.Put(1);wEnd.Put(2);wEnd.Put(hostStore.Head);wEnd.Put((byte)0);
        hostPeer.Send(wEnd,Protocol.PairChannel,DeliveryMethod.ReliableOrdered);
        hostNet.TriggerUpdate();

        var waitMs=dropExitAck?300:4500;
        sw.Restart();
        while(!hostAcked && sw.ElapsedMilliseconds<waitMs) {hostNet.PollEvents();guestNet.PollEvents();Thread.Sleep(3);}
        var wLeave=new NetDataWriter();wLeave.Put((byte)Message.Leave);
        hostPeer.Send(wLeave,Protocol.ControlChannel,DeliveryMethod.ReliableOrdered);
        hostNet.TriggerUpdate();
        sw.Restart();
        while(!guestLeft && sw.ElapsedMilliseconds<3000) {hostNet.PollEvents();guestNet.PollEvents();Thread.Sleep(3);}
        guestNet.Stop();hostNet.Stop();

        if(!dropExitAck)
        {
            Check(hostAcked && guestLeft && guestSawFinalBeforeLeave,"guest persisted final settlement and acked before Leave under simulated weak network");
            var guestReloaded=new HeroPairStore(guestDir,guestId,hostId);
            Check(guestReloaded.Current?.Final!=null && guestReloaded.Current?.Open==null && guestReloaded.Head==hostStore.Head,
                "guest disk copy has closed run immediately after host direct leave");
        }
        else
        {
            Check(!hostAcked && guestLeft,"bounded exit completes on ACK timeout without hanging");
            var hostReloaded=new HeroPairStore(hostDir,hostId,guestId);
            Check(hostReloaded.Current?.Final!=null && hostReloaded.DurableRevision==2,"host retains local durable settlement after exit ACK timeout");
        }
    }
    finally {dir.Delete(true);}
}
Console.WriteLine("PASS: "+assertions+" assertions");
