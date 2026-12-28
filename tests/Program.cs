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
var writer=new NetDataWriter();
#if THOIFNET_TEST
if (args is ["--test-build-only"])
{
    TestBuildChecks();
    Console.WriteLine("PASS: "+assertions+" isolated assertions");
    return;
}
#else
if (args is ["--test-build-only"])
    throw new InvalidOperationException("--test-build-only requires -p:THOIFNET_TEST=true");
#endif
if (args is ["--hero-packets"])
{
    HeroCombatSyncChecks(packetsOnly:true);
    Console.WriteLine("PASS: "+assertions+" Hero combat packet assertions");
    return;
}
if (args is ["--hero-dual"])
{
    HeroGuestRevivalChecks();
    HeroCombatSyncChecks();
    HeroHandoverChecks();
    Console.WriteLine("PASS: "+assertions+" Hero dual combat assertions");
    return;
}
if(args is ["--pair-startup-fixtures",var fixtureDirectory])
{
    PairStoreChecks.CreateStartupFixtures(fixtureDirectory);
    return;
}
#if THOIFNET_TEST
TestBuildChecks();
#endif
if(args is not ["--protocol-only"])
{
    PairStoreChecks.Run(Check);
    RuntimeChecks.Run(Check);
}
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

foreach(byte flags in new byte[]{0,1,2,3})
    Check((byte)Protocol.ReadHeroRules(new NetDataReader(new[]{flags}))==flags,"room challenge/DLC settings "+flags);
foreach(byte flags in new byte[]{0,1,2,3,4,5,6,7})
    Check((byte)Protocol.ReadHeroDlc(new NetDataReader(new[]{flags}))==flags,"peer DLC mask "+flags);
Reject(()=>Protocol.ReadHeroRules(new NetDataReader(new byte[]{4})),"unknown room rule");
Reject(()=>Protocol.ReadHeroDlc(new NetDataReader(new byte[]{8})),"unknown DLC bit");
Reject(()=>Protocol.ReadHeroDlc(new NetDataReader(Array.Empty<byte>())),"missing DLC mask");
Reject(()=>Protocol.ReadHeroDlc(new NetDataReader(new byte[]{1,2})),"trailing DLC mask bytes");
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
    var profile=MotionChecks.FlatFloor();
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

bool Near(float actual,float expected)=>Math.Abs(actual-expected)<.001f;
var critical60Hz=new PoseHistory<int>(PoseHistory.CriticalCapacity);
var ordinary60Hz=new PoseHistory<int>(PoseHistory.OrdinaryCapacity);
var ordinary20Hz=new PoseHistory<int>(PoseHistory.OrdinaryCapacity);
int beforeOldest16=0,beforeOldest8=0;
for(var i=0;i<120;i++)
{
    float now=i/60f;
    critical60Hz.Store(now,i);
    ordinary60Hz.Store(now,i);
    if(i%3==0) ordinary20Hz.Store(now,i);
    if(i<15) continue;
    if(critical60Hz.Observe(now-.180f,now).BeforeOldest) beforeOldest16++;
    if(ordinary60Hz.Observe(now-.180f,now).BeforeOldest) beforeOldest8++;
}
Check(Near(critical60Hz.Observe(1.8f,2).HistorySpanMs,250) && beforeOldest16==0 &&
    beforeOldest8==105,"60 Hz: 16 slots span 250 ms and cover all 105 frames at 180 ms playback");
Check(Near(ordinary20Hz.Observe(1.8f,2).HistorySpanMs,350),"20 Hz: eight slots span 350 ms");

#if THOIFNET_GAME_ASSERTIONS
RenderPose TestPose(float x,string sprite)=>new() {Position=new UnityEngine.Vector3(x,0,0),
    Rotation=UnityEngine.Quaternion.identity,AnimationId=1,AnimationTime=x,Sprite=sprite,
    Active=true,Visible=true,FlipX=x>0,FlipY=x<0,Loop=true,Particles=1};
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

        foreach(var delayMs in new[]{300,2500})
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
    Check(input.Expired!=continuousFirst && applied.Equals(expected) && input.BufferedEnd(jump,false,buffer>0)==null && buffer>0,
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
    Check(input.Expired && input.Held==shoot && input.ShotEnd(false)==null,
        "PR19 fresh shoot intent survives the frame while the movement stream is expired");
    Check(input.BufferedEnd(jump,false,true)==ActionStatus.Cancelled,
        "PR19 a fresh shot does not revive a jump buffered before the timeout");
    var freshJump=new InputSample(62,jump,0,0,0,0,0,0,0,0);
    input.Holds.Consume(jump,freshJump.Sequence,true);
    input.ReceiveEdgeSample(freshJump,jump,true,.05f,40.33f);
    Check(input.BufferedEnd(jump,false,true)==null && input.BufferedEnd(jump,false,false)==ActionStatus.Rejected &&
        input.BufferedEnd(jump,true,true)==ActionStatus.Cancelled,"jump waits for native dispatch or landing, rejects expiration and cancels on block");
    Check(input.BufferedEnd(32,false,true)==ActionStatus.Cancelled,
        "a fresh jump cannot revive a sprint buffered before the input timeout");
    input.Expire(40.64f);
    Check(input.Held==0 && input.ShotEnd(false)==ActionStatus.Cancelled &&
        input.BufferedEnd(jump,false,true)==ActionStatus.Cancelled,
        "PR19 another timeout clears post-timeout actions if the stream never resumes");
}
{
    var timeline=new SpriteTimeline();
    timeline.Reset(8,"initial");
    writer.Reset();Protocol.WriteVisual(writer,17,30,0,1,9,"target");
    var visual=Protocol.ReadVisual(new NetDataReader(writer.CopyData()));
    Check(visual==(17u,30u,(ushort)0,1u,9f,"target"),"Visual carries epoch, life, node, revision and host time");
    Check(timeline.Push(visual.Revision,visual.Time,visual.Sprite,12),"late Visual queues without another snapshot");
    Check(timeline.Sample(8.99f)=="initial" && timeline.Sample(9)=="target",
        "independent sprite playback switches a stationary entity at the effective time");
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

Check(Protocol.MapleChannel(1)!=Protocol.MapleChannel(2) && Protocol.MapleChannel(1)==Protocol.MapleChannel(1u+Protocol.MapleChannels),
    "independent ordered maple lifetimes");
for(byte channel=Protocol.MapleStart;channel<Protocol.ChannelsCount;channel++)
    Check(Protocol.ValidDelivery(Message.Spawn,channel,DeliveryMethod.ReliableOrdered) &&
        Protocol.ValidDelivery(Message.Despawn,channel,DeliveryMethod.ReliableOrdered) &&
        !Protocol.ValidDelivery(Message.Spawn,channel,DeliveryMethod.Unreliable) &&
        !Protocol.ValidDelivery(Message.PairRecord,channel,DeliveryMethod.ReliableOrdered),"maple lifecycle route "+channel);
Check(!Protocol.ValidDelivery(Message.Spawn,Protocol.ChannelsCount,DeliveryMethod.ReliableOrdered),"unknown lifecycle channel");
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
Check(Protocol.ValidDelivery(Message.Despawn,0,DeliveryMethod.Unreliable) &&
    !Protocol.ValidDelivery(Message.Despawn,Protocol.WorldChannel,DeliveryMethod.Unreliable) &&
    !Protocol.ValidDelivery(Message.Spawn,0,DeliveryMethod.Unreliable),"a despawn hint can bypass a gap, but spawns remain ordered");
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
    Protocol.RegularSnapshotBudget(12000,8,1000)==0,"ordinary visual quota yields to unsent messages and priority bytes");
Check(Protocol.RegularSnapshotBudget(9000,7,1000)==3000 && Protocol.RegularSnapshotBudget(9000,8,1000)==2000 &&
    Protocol.RegularSnapshotBudget(12500,0,1000)==0,"priority cap still bounds ordinary traffic on both sides of the queue threshold");
Check(Protocol.RegularSnapshotBudget(0,0,1000,true)==2000 && Protocol.RegularSnapshotBudget(11000,0,1000,true)==1000,
    "reduced visual rate keeps the priority limit even before reliable messages queue");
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
    Protocol.ValidDelivery(Message.HudAppearance,0,DeliveryMethod.ReliableOrdered),"HUD values and assets use distinct routes");
Check((byte)Message.HeroCombatPose == 73 && (byte)Message.HeroCombatSync == 74, "Hero real-time IDs");
foreach (var kind in new[] { Message.HeroCombatPose, Message.HeroCombatSync })
{
    bool poseMessage = kind == Message.HeroCombatPose;
    Check(Protocol.LatestOnly(kind) == poseMessage && !Protocol.CarriesRevision(kind), "Hero real-time classification " + kind);
    for (byte channel = 0; channel <= Protocol.ChannelsCount; channel++)
        foreach (var delivery in Enum.GetValues<DeliveryMethod>())
            Check(Protocol.ValidDelivery(kind, channel, delivery) ==
                (channel == Protocol.ControlChannel && delivery == (poseMessage ? DeliveryMethod.Sequenced : DeliveryMethod.ReliableOrdered)),
                "Hero real-time delivery " + kind);
}

void HeroGuestRevivalChecks()
{
    const uint epoch = 18;
    var attempt = Guid.NewGuid();
    var other = Guid.NewGuid();
    var gate = new HeroGuestCombatGate();
    var latch = new HeroResultHandoverLatch();
    var boundary = new HeroPairBoundary();
    var guest = new HeroDualLifeState();
    uint seq = 1;
    latch.Reset(epoch, attempt);
    boundary.BeginDualClientBattle(attempt.ToString("N"));
    Check(gate.Apply(epoch, attempt) && !gate.ResumeGuestLife(epoch, attempt, guest, ref seq, 2) &&
        gate.Advance(epoch, attempt, GuestCombatState.LocalP2Prepared) &&
        !gate.ResumeGuestLife(epoch, attempt, guest, ref seq, 2) &&
        gate.Advance(epoch, attempt, GuestCombatState.Fighting), "revival requires a started life");

    var dead = new HeroBattleResultPacket { Epoch = epoch, Attempt = attempt, Dead = true, FinalHp = 0, Provisional = true };
    var live = new HeroBattleResultPacket { Epoch = epoch, Attempt = attempt, FinalHp = 1,
        Facts = new HeroBattleFacts { HitTimes = 1, AllStageNoHit = 0 } };
    for (uint next = 2; next <= 3; next++)
    {
        guest.RecordDeath(host:false);
        Check(gate.State == GuestCombatState.Fighting && guest.GuestDead,
            "downed player can still receive stage XP before victory");
        Check(latch.Receive(dead).Item1 == HeroHandoverStatus.WaitingForPeer &&
            latch.Receive(dead).Item1 == HeroHandoverStatus.Ignored, "single death result per life");
        boundary.RecordPeerResult(2, attempt.ToString("N"));
        Check(!latch.ReleaseDeadGuest(live, boundary) && !latch.ReleaseDeadGuest(null, boundary) &&
            !latch.ReleaseDeadGuest(new HeroBattleResultPacket { Epoch = epoch, Attempt = other, Dead = true, Provisional = true }, boundary) &&
            !latch.ReleaseDeadGuest(new HeroBattleResultPacket { Epoch = epoch, Attempt = attempt, Dead = true }, boundary) &&
            latch.P2Ready && boundary.P2Submitted, "only staged matching death can be retired");
        Check(!gate.ResumeGuestLife(epoch - 1, attempt, guest, ref seq, next) &&
            !gate.ResumeGuestLife(epoch, other, guest, ref seq, next) &&
            !gate.ResumeGuestLife(epoch, attempt, guest, ref seq, next + 1) &&
            guest.GuestDead && seq == next - 1 && gate.State == GuestCombatState.Fighting, "reject unrelated revive");
        var timer = new HeroReviveTracker();
        Check(!timer.Tick(14.9f, false, true, true, true) && timer.Tick(.11f, false, true, true, true),
            "guest revive delay");
        Check(latch.ReleaseDeadGuest(dead, boundary) && !latch.ReleaseDeadGuest(dead, boundary) &&
            !latch.P2Ready && !boundary.P2Submitted && !boundary.AllowExplicitCapture(true) &&
            boundary.Diverged && !boundary.AllowAutoCapture && latch.Attempt == attempt, "revoke dead handover only");
        Check(gate.ResumeGuestLife(epoch, attempt, guest, ref seq, next) &&
            !gate.ResumeGuestLife(epoch, attempt, guest, ref seq, next) && seq == next && !guest.GuestDead &&
            gate.State == GuestCombatState.Fighting && HeroDualLifeState.GuestLocalSimulationAllowed(true, 5001, gate.State),
            "resume once at next life");
    }

    Check(latch.Victory(epoch, attempt, HeroVictoryKind.Ordinary).Item1 == HeroHandoverStatus.WaitingForPeer &&
        !boundary.RecordPeerResult(1, attempt.ToString("N")) && !boundary.AllowExplicitCapture(true), "victory needs fresh P2 facts");
    Check(gate.Advance(epoch, attempt, GuestCombatState.ResultSent) &&
        !gate.ResumeGuestLife(epoch, attempt, guest, ref seq, seq + 1), "live victory result is final");
    Check(latch.Receive(dead).Item1 == HeroHandoverStatus.Ignored && !latch.P2Ready,
        "an in-flight death report cannot replace final XP and wallet");
    Check(latch.Receive(live) == (HeroHandoverStatus.ReadyToSettle, HeroVictoryKind.Ordinary) &&
        boundary.RecordPeerResult(2, attempt.ToString("N")) && boundary.AllowExplicitCapture(true) &&
        !latch.ReleaseDeadGuest(dead, boundary) && latch.Receive(live).Item1 == HeroHandoverStatus.Ignored,
        "fresh revived life settles once");
    guest.RecordDeath(false);
    guest.RecordDeath(true);
    Check(!gate.ResumeGuestLife(epoch, attempt, guest, ref seq, seq + 1) &&
        latch.TryDecide() && !latch.ReleaseDeadGuest(dead, boundary), "no revive after wipe or terminal");
    Check(gate.Retry(epoch + 1) && !gate.ResumeGuestLife(epoch, attempt, guest, ref seq, seq + 1),
        "no old revive while retrying");
}
HeroGuestRevivalChecks();

void HeroCombatSyncChecks(bool packetsOnly = false)
{
    const uint epoch = 31, life = 4;
    var pose = new HeroPeerPosePacket {
        Epoch = epoch, LifeSeq = life, PosX = -23, PosY = 4, VelX = -10, VelY = 15,
        CoreX = -23, CoreY = 4.5f, CoreRadius = .15f, FacingRight = true,
        ClipIndex = 513, ClipTime = .25f, ClipLoop = true, Hp = 2, MaxHp = 3, Level = 4,
        Fragments = 2, Coins = 42, Q = -1, QTimes = 0, E = 24, ETimes = 3,
        Invincible = true, InvincibleTime = 1.5f, StateByte = 10,
        SampleTime = 123.25f, DelayGrowthMs = 47, EnemyBulletSpeedRate = .4f, Disarm = 1
    };
    byte[] Pose(HeroPeerPosePacket p)
    {
        var w = new NetDataWriter();
        HeroCombatSyncCodec.WritePose(w, p);
        return w.CopyData();
    }
    byte[] ActionBytes(HeroPeerAction a)
    {
        var w = new NetDataWriter();
        HeroCombatSyncCodec.Write(w, a);
        return w.CopyData();
    }
    void Corrupt(byte[] raw, Action<byte[]> read, int[] floats, params int[] flags)
    {
        for (int n = 0; n < raw.Length; n++) Reject(() => read(raw[..n]), "sync truncated at " + n);
        Reject(() => read(raw.Append((byte)0).ToArray()), "sync trailing bytes");
        foreach (int offset in flags)
        {
            var bad = raw.ToArray();
            bad[offset] = 2;
            Reject(() => read(bad), "sync invalid flag");
        }
        foreach (int offset in floats)
            foreach (float value in new[] { float.NaN, float.PositiveInfinity, float.NegativeInfinity, 1000001f, -1000001f })
            {
                var bad = raw.ToArray();
                BitConverter.GetBytes(value).CopyTo(bad, offset);
                Reject(() => read(bad), "sync invalid float at " + offset);
            }
    }
    var bytes = Pose(pose);
    var unlimited = pose with { QTimes = 9_999_999, ETimes = 9_999_998 };
    Check(HeroCombatSyncCodec.ReadPose(new(Pose(unlimited)), epoch, life, out var withUses) &&
        withUses.Equals(unlimited), "unlimited spell uses cannot suppress movement and hit detection");
    Check(bytes.Length == 101 && HeroCombatSyncCodec.ReadPose(new(bytes), epoch, life, out var copy) &&
        copy.Equals(pose), "pose full round trip");
    foreach (var pair in new[] { (epoch - 1,life), (epoch + 1,life), (epoch,life - 1), (epoch,life + 1) })
        Check(!HeroCombatSyncCodec.ReadPose(new(bytes),pair.Item1,pair.Item2,out _), "pose stale or future");
    Corrupt(bytes, b => HeroCombatSyncCodec.ReadPose(new(b), epoch, life, out _),
        new[] { 8,12,16,20,24,28,32,39,44,48,81,92,96 }, 36,43,80,85);
    foreach (float invalidTime in new[] { -1f, float.NaN, float.PositiveInfinity })
    {
        var invalidPose = bytes.ToArray();
        BitConverter.GetBytes(invalidTime).CopyTo(invalidPose, 87);
        Reject(() => HeroCombatSyncCodec.ReadPose(new(invalidPose), epoch, life, out _), "invalid guest clock");
    }
    foreach (var bad in new[] {
        pose with { Epoch = 0 }, pose with { LifeSeq = 0 }, pose with { Dead = true },
        pose with { Hp = 4 }, pose with { MaxHp = 0 }, pose with { CoreRadius = 0 },
        pose with { VelY = 1001 }, pose with { ClipTime = -1 }, pose with { Level = -1 },
        pose with { Q = -2 }, pose with { E = -100 }, pose with { QTimes = -2 },
        pose with { QTimes = 10_000_000 }, pose with { ETimes = 10_000_000 },
        pose with { Fragments = -2 }, pose with { Fragments = 3 }, pose with { Level = 101 },
        pose with { MaxHp = 101 }, pose with { Coins = -1 }, pose with { StateByte = 255 },
        pose with { InvincibleTime = float.NaN }, pose with { SampleTime = float.NaN },
        pose with { SampleTime = -1 }, pose with { SampleTime = float.PositiveInfinity },
        pose with { EnemyBulletSpeedRate = -1 }, pose with { EnemyBulletSpeedRate = 1.01f }, pose with { Disarm = -1 }
    }) Reject(() => Pose(bad), "pose write bounds");
    var dead = pose with { Hp = 0, Dead = true, Fragments = -1 };
    Check(HeroCombatSyncCodec.ReadPose(new(Pose(dead)),epoch,life,out var down) && down.Equals(dead), "dead pose");
    var flight = pose with { StateByte = 20, ImpactDamage = 5, ImpactCooldown = .25f,
        ImpactRate = 2, ImpactPropRate = 1.5f, FlightBomb = true };
    var flightBytes = Pose(flight);
    Check(flightBytes.Length == 118 && HeroCombatSyncCodec.ReadPose(new(flightBytes),epoch,life,out var fly) &&
        fly.Equals(flight), "flight impact and bonus");
    Corrupt(flightBytes, b => HeroCombatSyncCodec.ReadPose(new(b),epoch,life,out _),
        new[] { 100,104,108,112 }, 116);
    Reject(() => Pose(flight with { StateByte = 30 }), "sprint carrying flight bomb");
    Reject(() => Pose(flight with { StateByte = 10, FlightBomb = false }), "impact in normal state");
    var laser = new HeroPeerLaser { Emitter=0, PosX=2, PosY=-1, TypeRate=1 };
    var lasers = new HeroPeerLasers { Count=2, Angle=30, DamageRate=1, IntervalRate=.5f, IceRate=2, Scale=1,
        Active=new[] { laser, laser with { Emitter=2, PosY=5 } } };
    var beamBytes = Pose(pose with { Lasers=lasers });
    var firing = pose with { CircleAngle=240, CircleScale=255, CircleMask=3, CircleX=-19, CircleY=819 };
    var firingBytes = Pose(firing);
    Check(firingBytes.Length == bytes.Length + 7 &&
        HeroCombatSyncCodec.ReadPose(new(firingBytes),epoch,life,out var muzzle) && muzzle.Equals(firing),
        "ordinary shot shows the guest firing circle without a laser");
    Check(HeroCombatSyncCodec.ReadPose(new(Pose(flight with { CircleAngle=0, CircleScale=1, CircleMask=4, Lasers=lasers })),
        epoch,life,out var firingInFlight) && firingInFlight.CircleScale==1 && firingInFlight.Lasers.Count==2 &&
        firingInFlight.ImpactDamage==5, "fading circle precedes lasers after impact data");
    Reject(() => HeroCombatSyncCodec.ReadPose(new(firingBytes[..^1]),epoch,life,out _), "truncated muzzle offset");
    firingBytes[^5]=0;
    Reject(() => HeroCombatSyncCodec.ReadPose(new(firingBytes),epoch,life,out _), "empty circle renderer selection");
    firingBytes[^5]=3;
    firingBytes[^6]=0;
    Reject(() => HeroCombatSyncCodec.ReadPose(new(firingBytes),epoch,life,out _), "zero scale in a visible circle");
    Reject(() => Pose(dead with { CircleScale=255, CircleMask=3 }), "downed player cannot show a circle");
    Reject(() => Pose(pose with { CircleY=819 }), "hidden circle carries no muzzle offset");
    Reject(() => Pose(pose with { CircleAngle=1 }), "hidden circle carries no angle");
    var reused = new HeroPeerLaser[HeroPeerLasers.Limit];
    Check(beamBytes.Length == 147 &&
        HeroCombatSyncCodec.ReadPose(new(beamBytes),epoch,life,out var beam,reused) && beam.Lasers.Count==2 &&
        ReferenceEquals(beam.Lasers.Active,reused) && reused[0].Equals(laser) && reused[1].Equals(lasers.Active[1]) &&
        beam.Lasers.Angle==30 && beam.Lasers.IntervalRate==.5f, "two active lasers reuse receive storage");
    Check(lasers.TryGet(2,out var activeBeam) && activeBeam.PosY == 5 && !lasers.TryGet(1,out _) &&
        !(lasers with { Count=1 }).TryGet(2,out _), "only the latest pose's active emitters hit");
    // PlayerBeam also carries the host's visual obstruction result for P2.
    // A miss must clear the previous endpoint without consuming the next emitter.
    var replies = new NetDataWriter();
    for (ushort index = 0; index < HeroPeerLasers.Limit; ++index)
    {
        var ray = Protocol.DefaultPose;
        ray.Flags = 16;
        ray.X = -3.25f;
        ray.Y = index;
        replies.Put(0u);
        replies.Put(index);
        Protocol.WriteBeam(replies, new BeamState { Pose = ray, Phase = (byte)(index % 2 == 0 ? 4 : 0),
            HitX = 5.5f, HitY = -7 });
    }
    var replyReader = new NetDataReader(replies);
    Check(replies.Length == 20 * HeroPeerLasers.Limit, "mixed laser replies fit one world packet");
    for (ushort index = 0; index < HeroPeerLasers.Limit; ++index)
    {
        Check(replyReader.GetUInt() == 0 && replyReader.GetUShort() == index, "P2 laser emitter identity");
        var ray = Protocol.ReadBeam(replyReader);
        Check(ray.Pose.Flags == 16 && ray.Pose.X == -3.25f && ray.Pose.Y == index &&
            (index % 2 == 0 ? ray.Phase == 4 && ray.HitX == 5.5f && ray.HitY == -7 :
                ray.Phase == 0 && ray.HitX == 0 && ray.HitY == 0), "beam obstruction and clear");
    }
    Check(replyReader.AvailableBytes == 0, "no stale laser endpoint tail");
    Corrupt(beamBytes, b => HeroCombatSyncCodec.ReadPose(new(b),epoch,life,out _),
        new[] {101,105,109,113,117,122,126,130,135,139,143});
    Check(HeroCombatSyncCodec.ReadPose(new(bytes),epoch,life,out var released,reused) && released.Lasers.Count==0,
        "empty pose ends every laser even with a reused buffer");
    Check(HeroCombatSyncCodec.ReadPose(new(Pose(flight with { Lasers=lasers })),epoch,life,out var combined) &&
        combined.ImpactDamage==5 && combined.Lasers.Count==2, "laser tail follows movement impact");
    Reject(() => Pose(dead with { Lasers=lasers }), "dead actor cannot fire laser");
    Reject(() => Pose(pose with { Lasers=lasers with { Count=17 } }), "laser count cap");
    Reject(() => Pose(pose with { Lasers=lasers with { Active=new[] {laser,laser} } }), "duplicate laser emitter");
    Reject(() => Pose(pose with { Lasers=lasers with { IntervalRate=0 } }), "invalid laser fire interval");

    var shot = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerShot, Epoch = epoch, LifeSeq = life,
        ShotId = 41, BulletType = 50, PosX = 2, PosY = -2, Angle = 255, Speed = 20, Damage = 6, Exp = .1f,
        DamageRate = 1.2f, Scale = .75f, DamageType = 2, TypeRate = 1.75f };
    var end = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerShotEnd, Epoch = epoch, LifeSeq = life, ShotId = 41 };
    var credit = end with { Kind = HeroCombatSyncKind.PeerCredit, Exp = 2 };
    var hit = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerHit, Epoch = epoch, LifeSeq = life,
        HitId = 9, Amount = 2, HitKind = HeroHitKind.InstantKill };
    var bodyHit = hit with { Amount = 1, HitKind = HeroHitKind.Body };
    var revive = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerRevive, Epoch = epoch, LifeSeq = life + 1,
        PosX = -9, PosY = 12, Hp = 1 };
    var stage = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerStageCredit, Epoch = epoch, LifeSeq = life, Exp = 5 };
    var freeze = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerFreeze, Epoch = epoch, LifeSeq = life, EffectId = 1 };
    var clear = freeze with { Kind = HeroCombatSyncKind.PeerClear, EffectId = 2, PosX = -4.5f, PosY = 1, ClearRadius = 10 };
    var pull = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerAttraction, Epoch = epoch, LifeSeq = life,
        PosX = 5, PullStrength = 12, PullMinDistance = 2, PullInterval = .1f };
    var release = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerAttraction, Epoch = epoch, LifeSeq = life };
    var walls = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerWalls, Epoch = epoch, LifeSeq = life,
        WallMode=BattleWallMode.Centered, Top=9, Bottom=-6, Left=-12, Right=22 };
    var noWalls = new HeroPeerAction { Kind = HeroCombatSyncKind.PeerWalls, Epoch = epoch, LifeSeq = life };
    var bonus = freeze with { Kind=HeroCombatSyncKind.PeerFlightBomb };
    var direct = stage with { Kind=HeroCombatSyncKind.PeerDirectCredit };
    var supply = freeze with { Kind=HeroCombatSyncKind.PeerSupply, PosX=3.5f, DamageRate=2,
        TypeRate=1.2f, NormalRate=.75f, PropRate=3.5f };
    var pickup = freeze with { Kind=HeroCombatSyncKind.PeerPickup, RewardId=7 };
    var downed = new HeroPeerAction { Kind=HeroCombatSyncKind.PeerDowned, Epoch=epoch, LifeSeq=life };
    var stageLock = downed with { Kind=HeroCombatSyncKind.PeerStageLock, PosX=-2, PosY=5 };
    Check(pull.AttractionAt(-3) == 12 && pull.AttractionAt(10) == -12, "Suika pulls each actor towards her own side");
    Check(pull.AttractionAt(3) == 0 && pull.AttractionAt(6) == 0 && pull.AttractionAt(7) == 0,
        "each actor has a separate attraction dead zone");
    Check((pull with { PosX = 1000 }).AttractionAt(-5) == 12 && release.AttractionAt(-5) == 0,
        "pull works off screen and ends on release");
    foreach (var a in new[] { shot, end, credit, hit, bodyHit, hit with { Amount = 0, HitKind = HeroHitKind.Damage },
        revive, stage, clear, freeze, clear with { Kind = HeroCombatSyncKind.PeerAuxiliaryClear }, pull, release,
        walls, noWalls, bonus, direct, supply, pickup, downed, stageLock,
        stageLock with { Kind=HeroCombatSyncKind.PeerStageRelease }, downed with { Kind=HeroCombatSyncKind.PeerStageEntry } })
    {
        var packet = ActionBytes(a);
        int id = (int)a.Kind;
        int length = id switch {
            1 => 54, 2 or 6 or 8 or 12 or 20 => 13, 3 or 22 or 41 or 42 => 17,
            4 => 18, 5 => 21, 7 or 9 or 10 => 25, 11 => 26, 21 => 33, 40 or 43 => 9, _ => -1
        };
        Check(packet[0] == id && packet.Length == length &&
            HeroCombatSyncCodec.Read(new(packet),epoch,life,out var decoded) && decoded.Equals(a), "sync round trip " + id);
        foreach (var pair in new[] { (epoch - 1,life), (epoch + 1,life), (epoch,life - 1), (epoch,life + 1) })
            Check(!HeroCombatSyncCodec.Read(new(packet),pair.Item1,pair.Item2,out _), "sync epoch and exact life " + id);
        Corrupt(packet, b => HeroCombatSyncCodec.Read(new(b),epoch,life,out _),
            id switch { 1 => new[] {17,21,25,29,33,37,41,45,50}, 3 => new[] {13}, 5 => new[] {9,13,17},
                6 or 20 => new[] {9}, 7 or 9 => new[] {13,17,21}, 10 => new[] {9,13,17,21},
                11 => new[] {10,14,18,22}, 21 => new[] {13,17,21,25,29}, 41 or 42 => new[] {9,13}, _ => Array.Empty<int>() });
        if (a.Kind == HeroCombatSyncKind.PeerShot)
        {
            packet[49] = 4;
            Reject(() => HeroCombatSyncCodec.Read(new(packet),epoch,life,out _), "unknown damage type");
        }
        if (a.Kind == HeroCombatSyncKind.PeerHit)
        {
            packet[17] = 3;
            Reject(() => HeroCombatSyncCodec.Read(new(packet),epoch,life,out _), "unknown hit kind");
        }
        packet[0] = 255;
        Reject(() => HeroCombatSyncCodec.Read(new(packet),epoch,life,out _), "unknown sync kind");
        Reject(() => ActionBytes(a with { Epoch = 0 }), "zero epoch");
        Reject(() => ActionBytes(a with { LifeSeq = 0 }), "zero life");
    }
    foreach (var bad in new[] {
        shot with { ShotId = 0 }, shot with { BulletType = 0 }, shot with { BulletType = 999 },
        supply with { NormalRate = -1 }, supply with { PropRate = 1001 },
        shot with { BulletType = 200006 }, shot with { Damage = -1 }, shot with { Exp = -1 },
        shot with { Angle = 361 }, shot with { Speed = 1001 }, shot with { DamageRate = -1 },
        shot with { DamageType = 4 }, shot with { TypeRate = -1 }, shot with { TypeRate = float.NaN },
        shot with { Scale = 0 }, end with { ShotId = 0 }, credit with { Exp = 0 }, credit with { ShotId = 0 },
        hit with { HitId = 0 }, hit with { Amount = -1 }, revive with { LifeSeq = 1 }, revive with { Hp = 2 },
        stage with { Exp = 0 }, stage with { Exp = -1 }, bodyHit with { Amount = 2 }, hit with { HitKind = (HeroHitKind)3 },
        clear with { EffectId = 0 }, freeze with { EffectId = 0 }, clear with { ClearRadius = 0 }, clear with { ClearRadius = -1 },
        pull with { PullStrength = -1 }, pull with { PullMinDistance = -1 }, pull with { PullInterval = -1 },
        pull with { PullInterval = 0 }, pull with { PullInterval = 11 },
        walls with { Left=22 }, walls with { Top=-7 }, walls with { WallMode=(BattleWallMode)3 },
        noWalls with { Bottom=1 }, bonus with { EffectId=0 }, direct with { Exp=-1 },
        supply with { EffectId=0 }, pickup with { RewardId=-1 }
    }) Reject(() => ActionBytes(bad), "sync write bounds");
    if (packetsOnly) return;

    var impacts = new HeroMovementHitFilter();
    impacts.BeginStep(30);
    Check(impacts.Enter(1,0,0) && !impacts.Enter(1,0,0) && impacts.Enter(2,0,0), "one sprint hit per target");
    impacts.BeginStep(30);
    Check(!impacts.Enter(1,2,0), "continuous sprint does not hit twice");
    impacts.BeginStep(10);
    Check(!impacts.Enter(1,2,0), "ordinary movement cannot hit");
    impacts.BeginStep(20);
    Check(impacts.Enter(1,3,.25f), "flight enters collider");
    impacts.BeginStep(20);
    Check(!impacts.Enter(1,3.1,.25f), "flight cooldown");
    Check(!impacts.BeginStep(20,.17f) && impacts.BeginStep(20,.01f) && !impacts.Enter(1,3.2,.25f),
        "missing flight pose does not rearm contact damage");
    impacts.BeginStep(20);
    Check(impacts.Enter(1,3.3,.25f), "flight repeat after cooldown");
    impacts.BeginStep(20);
    impacts.BeginStep(20);
    Check(impacts.Enter(1,3.4,.25f), "flight re-enters after exit");

    var awards = new HeroExperienceCredit();
    var received = new HeroExperienceCredit();
    Check(awards.Add(1.25f) && received.Receive(awards.Total) == 1.25f, "proxy contact hit XP");
    Check(awards.Add(5) && awards.Total == 6.25f && received.Receive(awards.Total) == 5, "proxy lethal DesExp");
    Check(received.Receive(awards.Total) == 0 && received.Receive(1.25f) == 0 &&
        received.Total == 6.25f, "duplicate or older credit ignored");
    Check(awards.Add(.5f) && received.Receive(awards.Total) == .5f, "later OnHit on same shot");
    var delayed = new HeroExperienceCredit();
    Check(delayed.Receive(awards.Total) == 6.75f && delayed.Receive(1) == 0, "cumulative credit survives coalescing");
    foreach (float bad in new[] { 0, -1, float.NaN, float.PositiveInfinity, 1000001 })
        Check(!awards.Add(bad) && received.Receive(bad) == 0 && awards.Total == received.Total, "invalid XP ignored");

    foreach (bool guestAffected in new[] { false, true })
        foreach (bool hostAffected in new[] { false, true })
            foreach (float hostRate in new[] { 0, .5f, 1, 2 })
            {
                float effective = HeroShotSpeed.Effective(12, guestAffected, 1.5f);
                float proxyRate = HeroShotSpeed.LocalRate(hostRate, proxy:true);
                Check(effective == (guestAffected ? 18 : 12) &&
                    HeroShotSpeed.Effective(effective, hostAffected, proxyRate) == effective,
                    "host multiplier not applied twice");
                Check(HeroShotSpeed.LocalRate(hostRate, proxy:false) == hostRate && (1 - proxyRate) * 10 == 0,
                    "P1 rate untouched and proxy P1 damping neutral");
            }

    var sameLife = new HeroDualLifeState();
    uint sequence = 1;
    sameLife.RecordDeath(false);
    sameLife.ObserveGuestAlive();
    Check(!sameLife.GuestDead && sequence == 1, "native P2 return clears stale down state");
    Check(sameLife.AdoptGuestRevive(ref sequence, 2) && sequence == 2 && !sameLife.GuestDead,
        "already living P2 still adopts reliable revive");
    sameLife.RecordDeath(false);
    Check(!sameLife.AdoptGuestRevive(ref sequence, 2) && !sameLife.AdoptGuestRevive(ref sequence, 4) &&
        sameLife.GuestDead && sequence == 2, "stale or future revive cannot clear another death");
    Check(sameLife.AdoptGuestRevive(ref sequence, 3) && !sameLife.GuestDead && sequence == 3,
        "downed P2 adopts next revive");
    sameLife.RecordDeath(true);
    sameLife.RecordDeath(false);
    sameLife.ObserveGuestAlive();
    Check(sameLife.TeamDown && !sameLife.AdoptGuestRevive(ref sequence, 4) && sequence == 3,
        "team wipe cannot be undone by a late revive");

    var atomic = new NetDataWriter();
    atomic.Put((byte)Message.HeroCombatPose);
    var badPose = pose with { StateByte = 255 };
    var badShot = shot with { Scale = 0 };
    Check(!HeroCombatSyncCodec.IsValid(badPose) && !HeroCombatSyncCodec.IsValid(badShot), "preflight invalid local samples");
    Reject(() => HeroCombatSyncCodec.WritePose(atomic, badPose), "invalid pose before write");
    Reject(() => HeroCombatSyncCodec.Write(atomic, badShot), "invalid shot before write");
    Check(atomic.Length == 1 && HeroCombatSyncCodec.IsValid(pose) && HeroCombatSyncCodec.IsValid(shot),
        "invalid local samples leave writer and next sample intact");

    var filter = new HeroProxyHitFilter();
    filter.BeginStep(0, false, 0);
    Check(filter.Enter(1, 1, 0) && !filter.Enter(1, 1, 0) && !filter.Enter(2, 1, 0), "one hit per step");
    filter.BeginStep(1.99, false, 0);
    Check(!filter.Enter(1, 1, 1.99) && !filter.Enter(3, 1, 1.99), "predicted immunity");
    filter.BeginStep(2, false, 0);
    Check(!filter.Enter(1, 1, 2) && !filter.Enter(3, 1, 2) && filter.Enter(1, 2, 2), "stay suppressed and reused lifetime allowed");
    filter.BeginStep(4, true, 1);
    Check(!filter.Enter(4, 0, 4), "guest invincible");
    filter.BeginStep(4.9, false, 0);
    Check(!filter.Enter(5, 0, 4.9), "guest invincibility time extends prediction");
    filter.BeginStep(5, false, 0);
    Check(filter.Enter(4, 0, 5), "hazard reentry");
    filter.Reset();
    filter.BeginStep(0, false, 0);
    Check(filter.Enter(4, 0, 0), "new life clears overlap and prediction");
    filter.BeginStep(1, false, 0);
    Check(!filter.Enter(4, 0, 1, continuous:true), "a lingering laser respects immunity");
    filter.BeginStep(2, false, 0);
    Check(filter.Enter(4, 0, 2, continuous:true), "a lingering laser hits again without leaving the collider");
    filter.BeginStep(4, false, 0);
    Check(filter.Enter(5, 0, 4, continuous:true, body:true), "body contact can enter stun");
    filter.BeginStep(5, false, 0);
    Check(filter.Enter(5, 0, 5, continuous:true, body:true), "native body cooldown expires during overlap");
    filter.BeginStep(6, true, 9999);
    Check(!filter.Enter(5, 0, 6, continuous:true), "scripted immunity blocks continuing damage");
    filter.BeginStep(8, false, 0);
    Check(filter.Enter(5, 0, 8, continuous:true), "cancelled scripted immunity cannot protect the rest of the round");

    var timer = new HeroReviveTracker();
    Check(!timer.Tick(14, false, true, true, true) && !timer.Tick(30, true, true, true, true) &&
        timer.Elapsed == 14 && timer.Tick(1, false, true, true, true) && timer.Elapsed == 0, "15 second revive including pause");
    foreach (var state in new[] {(false,true,true),(true,false,true),(true,true,false)})
    {
        timer.Tick(14,false,true,true,true);
        Check(!timer.Tick(1,false,state.Item1,state.Item2,state.Item3) && timer.Elapsed == 0, "revive canceled");
    }
    var lives = new HeroDualLifeState();
    foreach (bool host in new[] { false, true })
    {
        lives.Reset();
        lives.RecordDeath(host);
        lives.Revive(host);
        lives.RecordDeath(!host);
        Check(!lives.TeamDown, "opposite death after revive");
        lives.RecordDeath(host);
        lives.Revive(!host);
        Check(lives.TeamDown, "team wipe terminal until reset");
    }
}
HeroCombatSyncChecks();
Check((byte)Message.HeroCombatInit==70 && (byte)Message.HeroCombatReady==71 &&
    (byte)Message.HeroCombatResult==72,"Hero combat IDs");
foreach (var type in new[]{Message.HeroCombatInit,Message.HeroCombatReady,Message.HeroCombatResult})
{
    Check(!Protocol.LatestOnly(type) && Protocol.ReliableChannel(type)==Protocol.ControlChannel,"Hero ordered control "+type);
    Check(Protocol.CarriesRevision(type)==(type==Message.HeroCombatInit),"Hero revision "+type);
    for (byte channel=0; channel<=Protocol.ChannelsCount; channel++)
        foreach (var delivery in Enum.GetValues<DeliveryMethod>())
            Check(Protocol.ValidDelivery(type,channel,delivery)==
                (channel==Protocol.ControlChannel && delivery==DeliveryMethod.ReliableOrdered),"Hero route "+type);
}
#if !THOIFNET_TEST
foreach (int id in new[] { 68, 75, 76, 77, 78, 79, 80 })
{
    Check(!Protocol.LatestOnly((Message)id) && !Protocol.CarriesRevision((Message)id), "release excludes test message " + id);
    for (byte channel = 0; channel <= Protocol.ChannelsCount; channel++)
        foreach (var delivery in Enum.GetValues<DeliveryMethod>())
            Check(!Protocol.ValidDelivery((Message)id, channel, delivery), "release rejects test delivery " + id);
}
#endif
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
    writer.Reset();Protocol.WriteLatestInput(writer,inputEpoch,continuous,2f,74,new uint[]{0,8,0,0,0});writer.Put((byte)edgeCount);
    for(var i=0;i<edgeCount;i++) Protocol.WriteEdge(writer,(uint)i+1,32,pendingEdges[i],1f);
    return writer.CopyData();
}
var lost=InputPacket(new InputSample(10,1,0,0,0,0,0,0,0,0),2);
var recoveredPacket=InputPacket(latest,pendingEdges.Length);
Check(recoveredPacket.Length==7+Protocol.InputSize+Protocol.InputClockAndHoldsSize+Protocol.RedundantEdges*Protocol.InputEdgeSize,"one continuous sample plus all eight redundant edges");
var inputReader=new NetDataReader(recoveredPacket);
Check(inputReader.GetByte()==(byte)Message.Input && inputReader.GetUInt()==inputEpoch &&
    Protocol.ReadInputCount(inputReader)==1 && Protocol.ReadInput(inputReader).Equals(latest),"latest input survives a dropped datagram");
Check(Protocol.Float(inputReader)==2f && inputReader.GetByte()==74,"continuous input carries guest monotonic time and delay growth");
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
    writer.Put(2f);writer.Put((byte)0);for(var i=0;i<5;i++) writer.Put(0u);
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
var jittered=basis;jittered.Z=.000001f;jittered.ScaleX+=.000001f;
writer.Reset();Protocol.WritePose(writer,jittered,basis);
Check(writer.Length==10,"rotation roundoff does not resend depth and scale");
writer.Reset();Protocol.WriteSpawnNode(writer,jittered,"");
var precise=Protocol.ReadSpawnNode(new NetDataReader(writer.CopyData())).Pose;
Check(precise.Z==jittered.Z && precise.ScaleX==jittered.ScaleX,"spawn preserves exact depth and scale");
var tiny=basis;tiny.ScaleX=.000001f;
var flipped=tiny;flipped.ScaleX=-tiny.ScaleX;flipped.Z=.00002f;
writer.Reset();Protocol.WritePose(writer,flipped,tiny);
var actualFlip=Protocol.ReadPose(new NetDataReader(writer.CopyData()),tiny);
Check(actualFlip.ScaleX==flipped.ScaleX && actualFlip.Z==flipped.Z,"small scale signs and depth changes survive");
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
writer.Reset();Protocol.WriteSnapshotHeader(writer,7,51,101,3.25f,true,false);
writer.Put((ushort)1);writer.Put(99u);writer.Put((ushort)0);
Protocol.WritePose(writer,moved,basis);var nextFragment=writer.CopyData();
var nextRead=new NetDataReader(nextFragment);
Check(Protocol.ReadSnapshotHeader(nextRead)==(7u,51u,101u,3.25f,true,false) && nextRead.Position==Protocol.SnapshotHeaderSize &&
    Protocol.ReadSnapshotGroup(nextRead)==(99u,1,false) && nextRead.GetUShort()==0 && Protocol.ReadPose(nextRead,basis).X==7 && nextRead.EndOfData,
    "continuation is independently decodable when camera packet is lost");
var leafBase=basis;leafBase.Flags=3;leafBase.Z=.125f;leafBase.ScaleY=1.5f;
var leaf=leafBase;leaf.X=-31.9953f;leaf.Y=15.1537f;leaf.Qz=-.7071068f;leaf.Qw=.7071068f;
writer.Reset();
Check(Protocol.TryWriteMaple(writer,32767,leaf,leafBase) && writer.Length==8,"maple sends one absolute planar pose");
var packedLeaf=writer.CopyData();
for(int n=0;n<packedLeaf.Length;n++)
    Reject(()=>
    {
        var cut=new NetDataReader(packedLeaf[..n]);
        Protocol.ReadSnapshotGroup(cut);
        Protocol.ReadMaple(cut,leafBase);
    },"truncated maple snapshot "+n);
writer.Put((ushort)512);writer.Put(90001u);
var mixedGroups=new NetDataReader(writer.CopyData());
Check(Protocol.ReadSnapshotGroup(mixedGroups)==(32767u,1,true),"compact group can be identified before spawn");
var decodedLeaf=Protocol.ReadMaple(mixedGroups,leafBase);
Check(Math.Abs(decodedLeaf.X-leaf.X)<=1f/2048 && Math.Abs(decodedLeaf.Y-leaf.Y)<=1f/2048 &&
    Math.Abs(decodedLeaf.Qz-leaf.Qz)<.00003f && decodedLeaf.Z==leafBase.Z &&
    decodedLeaf.Flags==leafBase.Flags && decodedLeaf.ScaleY==leafBase.ScaleY &&
    Protocol.ReadSnapshotGroup(mixedGroups)==(90001u,512,false) && mixedGroups.EndOfData,"maple uses spawn baseline without consuming next group");
writer.Reset();
var farLeaf=leaf;farLeaf.X=32;
var deepLeaf=leaf;deepLeaf.Z+=.01f;
Check(Protocol.FitsPackedXY(leaf) && !Protocol.FitsPackedXY(farLeaf),"ordinary snapshots fall back before a coordinate would overflow");
int packedNode=511|Protocol.SparseNode|Protocol.PackedXY;
Check((packedNode&Protocol.NodeIndexMask)==511 && (packedNode&Protocol.SparseNode)!=0 &&
    ((512|Protocol.PackedXY)&Protocol.NodeIndexMask)==512,"sparse and packed flags leave invalid node indices out of range");
Protocol.WritePose(writer,deepLeaf,leafBase,packedXY:true);
var shortPose=writer.CopyData();
for(int n=0;n<shortPose.Length;n++)
    Reject(()=>Protocol.ReadPose(new NetDataReader(shortPose[..n]),leafBase,true),"truncated packed node "+n);
writer.Reset();
Protocol.WritePose(writer,deepLeaf,leafBase);
var smallPose=Protocol.ReadPose(new NetDataReader(shortPose),leafBase,true);
Check(writer.Length==shortPose.Length+4 && smallPose.Z==deepLeaf.Z && smallPose.ScaleY==deepLeaf.ScaleY &&
    Math.Abs(smallPose.X-deepLeaf.X)<=1f/2048 && Math.Abs(smallPose.Y-deepLeaf.Y)<=1f/2048 &&
    Math.Abs(smallPose.Qz-deepLeaf.Qz)<.00003f,"packed XY preserves full pose extensions");
writer.Reset();
Check(!Protocol.TryWriteMaple(writer,32768,leaf,leafBase) && !Protocol.TryWriteMaple(writer,1,farLeaf,leafBase) &&
    !Protocol.TryWriteMaple(writer,1,deepLeaf,leafBase) && !Protocol.TryWriteMaple(writer,1,changed,changed) &&
    writer.Length==0,"large IDs, coordinates, depth and 3D turns use the full group");
foreach(ushort invalid in new ushort[]{0,513,32767,32768})
{
    writer.Reset();writer.Put(invalid);writer.Put(1u);
    Reject(()=>Protocol.ReadSnapshotGroup(new NetDataReader(writer.CopyData())),"invalid snapshot group "+invalid);
}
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
var cameraTransit=new NetworkTiming();
for(int i=0;i<180;i++) cameraTransit.ObserveClock(i/60f,30+i/60f,200);
Check(cameraTransit.DelayGrowthMs==0,"constant clock offset and stable latency cause no congestion");
for(int i=180;i<200;i++) cameraTransit.ObserveClock(i/60f,30+i/60f+(i-180)*.008f,200);
Check(cameraTransit.DelayGrowthMs>=50,"increasing camera transit detects a growing queue before the ping changes");
cameraTransit.Reset();
Check(cameraTransit.DelayGrowthMs==0,"changing round clears queue feedback");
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
        var oldKey=Protocol.Key(33,"game","mod");
        DisconnectReason? rejected=null;
        clientEvents.PeerDisconnectedEvent+=(p,info)=>rejected=info.Reason;
        foreach(var (hostKey,guestKey,versions) in new[]{(key,oldKey,"34 host / 33 guest"),(oldKey,key,"33 host / 34 guest")})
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
    Check(serverPeer!=null && clientPeer!=null,"34 host / 34 guest connect UDP "+simulated);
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
#if THOIFNET_TEST
void TestBuildChecks()
{
    IsolatedChecks.Run(Check, Reject);
    Check(Protocol.ValidDelivery(Message.TestHudPositions,0,DeliveryMethod.Unreliable),"test HUD positions use latest-only delivery");
    Check((byte)Message.MovementControl==75 && (byte)Message.MovementPose==76 &&
        (byte)Message.PatternStart==77 && (byte)Message.PatternEnd==78 &&
        (byte)Message.ClownpieceDerived==79 && (byte)Message.ClownpieceProxy==80,"pilot message IDs");
    foreach(var type in new[]{Message.MovementControl,Message.ClownpieceProxy})
        Check(Protocol.ValidDelivery(type,Protocol.ControlChannel,DeliveryMethod.ReliableOrdered) &&
            !Protocol.ValidDelivery(type,Protocol.ControlChannel,DeliveryMethod.Unreliable),"ordered pilot control "+type);
    Check(Protocol.ValidDelivery(Message.MovementPose,0,DeliveryMethod.Unreliable) &&
        !Protocol.ValidDelivery(Message.MovementPose,0,DeliveryMethod.ReliableOrdered),"movement pose uses latest-only delivery");
    foreach(var type in new[]{Message.PatternStart,Message.PatternEnd,Message.ClownpieceDerived})
    {
        for(byte channel=Protocol.MapleStart;channel<Protocol.ChannelsCount;channel++)
            Check(Protocol.ValidDelivery(type,channel,DeliveryMethod.ReliableOrdered),"ordered pattern route "+type+" "+channel);
        Check(!Protocol.ValidDelivery(type,Protocol.ControlChannel,DeliveryMethod.ReliableOrdered) &&
            !Protocol.ValidDelivery(type,Protocol.ControlChannel,DeliveryMethod.Unreliable),"pattern rejects control channel "+type);
    }

    // Phase 5B-1a: PatternStream codec, chunking, validation, and tombstone state machine.
    for(uint batch=0;batch<16;batch++)
    {
        var ch=PatternCodec.ChannelForBatch(batch);
        Check(ch>=5 && ch<=8 && ch==(byte)(5+(int)(batch%4u)),"PatternCodec channel stays in 5..8");
    }

    const ulong Mask40=0xFFFFFFFFFFUL;
    foreach(var (originX,inFixed) in new[]{(5f,false),(-5f,true)})
    {
        var flags=PatternFlags.Uniform|(inFixed?PatternFlags.InFixed:PatternFlags.None);
        var uniform=new PatternStartPacket(
            epoch:1,stageEnter:1,batchId:7,streamSeq:1,emitterSlot:1,bulletId:50,bornStep:257,
            flags:flags,pointOffset:0,pointCount:40,pointMask:Mask40,
            originX:originX,originY:7.5f,firstAngleDeg:-13f,signedDeltaDeg:-3.94873047f,
            speed:10f,radius:0.2025f,scale:0.9f,fixedDt:0.02f,damage:0f);
        var encoded=PatternCodec.EncodeStartBatches(uniform);
        Check(encoded.Length==1 && (encoded[0].Flags&PatternFlags.IsFinal)!=0,"uniform 40-point fan encodes in 1 final packet");
        var w=new NetDataWriter();
        PatternCodec.WriteStart(w,in encoded[0]);
        Check(w.Length<100 && w.Length<=PatternCodec.MaxPayloadBytes,"uniform 40-point fan stays under 100 bytes");
        var r=new NetDataReader(w.Data,0,w.Length);
        Check(PatternCodec.TryReadStart(r,out var decoded) && r.AvailableBytes==0 &&
            decoded.Epoch==1 && decoded.BatchId==7 && decoded.BulletId==50 && decoded.BornStep==257 &&
            decoded.PointCount==40 && decoded.PointMask==Mask40 &&
            decoded.OriginX==originX && decoded.OriginY==7.5f &&
            decoded.FirstAngleDeg==-13f && decoded.SignedDeltaDeg==-3.94873047f &&
            ((decoded.Flags&PatternFlags.InFixed)!=0)==inFixed &&
            (decoded.Flags&PatternFlags.Uniform)!=0 && (decoded.Flags&PatternFlags.IsFinal)!=0 &&
            decoded.Points.Length==0,"uniform 40-point fan round-trips losslessly");
        var extra=new NetDataWriter();
        extra.Put(w.Data,0,w.Length);
        extra.Put((byte)0);
        Check(!PatternCodec.TryReadStart(new NetDataReader(extra.Data,0,extra.Length),out _),"PatternStart rejects trailing byte");
    }

    // Hole mask and non-uniform 40-point batch.
    {
        var holes=new List<PatternPointEntry>();
        ulong expectedMask=0;
        for(int i=0;i<40;i++)
        {
            if(i is 5 or 19 or 20 or 31) continue;
            holes.Add(new PatternPointEntry((byte)i,0,-13f-i*3.9f,i%2==0?0f:1f));
            expectedMask|=1UL<<i;
        }
        var nonUniform=new PatternStartPacket(
            1,1,12,1,2,50,331,PatternFlags.InFixed,0,0,0,5f,7.5f,-13f,-3.9f,10f,0.2025f,0.9f,0.02f,0f,holes.ToArray());
        var batches=PatternCodec.EncodeStartBatches(nonUniform);
        Check(batches.Length==1 && batches[0].PointMask==expectedMask && batches[0].PointCount==36,"hole mask preserves missing points");
        var w=new NetDataWriter();
        PatternCodec.WriteStart(w,in batches[0]);
        Check(w.Length<=PatternCodec.MaxPayloadBytes,"non-uniform 36-point batch fits MaxPayloadBytes");
        Check(PatternCodec.TryReadStart(new NetDataReader(w.Data,0,w.Length),out var decoded) &&
            decoded.Points.Length==36 && decoded.PointMask==expectedMask && decoded.Points[0].PointIndex==0 &&
            decoded.Points[5].PointIndex==6,"non-uniform hole batch round-trips");
    }

    // >64 points split across windows and sub-batches, first sub-batch usable before IsFinal.
    {
        var entries=new List<PatternPointEntry>();
        for(int i=0;i<70;i++) entries.Add(new PatternPointEntry((byte)i,0,-10f-i,0f));
        // Also pack multi-shot sub-entries so the first 64-bit window exceeds 88 entries (960B).
        for(int i=0;i<30;i++) entries.Add(new PatternPointEntry((byte)i,1,-10f-i-0.5f,1f));
        var big=new PatternStartPacket(
            1,1,20,10,3,50,400,PatternFlags.None,0,0,0,-5f,7.5f,-10f,-1f,10f,0.2025f,0.9f,0.02f,0f,entries.ToArray());
        var chunks=PatternCodec.EncodeStartBatches(big);
        Check(chunks.Length==3,"100 entries spanning 0..69 split into 3 sub-batches");
        Check((chunks[0].Flags&PatternFlags.IsFinal)==0 && (chunks[1].Flags&PatternFlags.IsFinal)==0 &&
            (chunks[2].Flags&PatternFlags.IsFinal)!=0,"only final sub-batch sets IsFinal");
        var tracker=new PatternStreamTracker(1);
        for(int i=0;i<chunks.Length;i++)
        {
            var w=new NetDataWriter();
            PatternCodec.WriteStart(w,in chunks[i]);
            Check(w.Length<=PatternCodec.MaxPayloadBytes,$"sub-batch {i} fits MaxPayloadBytes");
            Check(PatternCodec.TryReadStart(new NetDataReader(w.Data,0,w.Length),out var decoded),"sub-batch decodes");
            var st=tracker.ApplyStart(decoded,out var opened);
            Check(st==ApplyStatus.Accepted && opened!=0,"sub-batch opens points immediately without waiting for IsFinal");
            if(i==1)
                Check(tracker.ApplyStart(decoded,out var dupSub)==ApplyStatus.Duplicate && dupSub==0,
                    "replaying multi-shot sub-batch is deduplicated");
        }
        Check(tracker.ActiveBatchCount==1,"chunked batch tracks as one active batch");
    }

    // Reject NaN/Infinity/out-of-range/duplicate-trailing packets.
    {
        var nanPkt=new PatternStartPacket(1,1,30,1,1,50,10,PatternFlags.Uniform,0,1,1UL,float.NaN,0f,0f,0f,10f,0.2f,1f,0.02f,0f);
        var nw=new NetDataWriter();
        nw.Put(nanPkt.Epoch);nw.Put(nanPkt.StageEnter);nw.Put(nanPkt.BatchId);nw.Put(nanPkt.StreamSeq);
        nw.Put(nanPkt.EmitterSlot);nw.Put(nanPkt.BulletId);nw.Put(nanPkt.BornStep);nw.Put((byte)nanPkt.Flags);
        nw.Put(nanPkt.PointOffset);nw.Put(nanPkt.PointCount);nw.Put(nanPkt.PointMask);
        nw.Put(float.NaN);nw.Put(0f);nw.Put(0f);nw.Put(0f);nw.Put(10f);nw.Put(0.2f);nw.Put(1f);nw.Put(0.02f);nw.Put(0f);
        Check(!PatternCodec.TryReadStart(new NetDataReader(nw.Data,0,nw.Length),out _),"PatternStart rejects NaN");

        var infPkt=new NetDataWriter();
        infPkt.Put(1u);infPkt.Put(1u);infPkt.Put(31u);infPkt.Put(1u);infPkt.Put((ushort)1);infPkt.Put((ushort)50);
        infPkt.Put(10);infPkt.Put((byte)PatternFlags.Uniform);infPkt.Put((byte)0);infPkt.Put((byte)1);infPkt.Put(1UL);
        infPkt.Put(0f);infPkt.Put(0f);infPkt.Put(0f);infPkt.Put(0f);infPkt.Put(float.PositiveInfinity);infPkt.Put(0.2f);infPkt.Put(1f);infPkt.Put(0.02f);infPkt.Put(0f);
        Check(!PatternCodec.TryReadStart(new NetDataReader(infPkt.Data,0,infPkt.Length),out _),"PatternStart rejects Infinity");

        var badCount=new NetDataWriter();
        badCount.Put(1u);badCount.Put(1u);badCount.Put(32u);badCount.Put(1u);badCount.Put((ushort)1);badCount.Put((ushort)50);
        badCount.Put(10);badCount.Put((byte)PatternFlags.Uniform);badCount.Put((byte)0);badCount.Put((byte)65);badCount.Put(1UL);
        badCount.Put(0f);badCount.Put(0f);badCount.Put(0f);badCount.Put(0f);badCount.Put(10f);badCount.Put(0.2f);badCount.Put(1f);badCount.Put(0.02f);badCount.Put(0f);
        Check(!PatternCodec.TryReadStart(new NetDataReader(badCount.Data,0,badCount.Length),out _),"PatternStart rejects PointCount>64");

        var endPkt=new PatternEndPacket(1,7,2,300,PatternEndReason.OnHit,true,0,0b1011UL);
        var ew=new NetDataWriter();
        PatternCodec.WriteEnd(ew,in endPkt);
        Check(ew.Length==PatternCodec.EndPacketSize,"PatternEnd encodes to 27 bytes");
        Check(PatternCodec.TryReadEnd(new NetDataReader(ew.Data,0,ew.Length),out var endOut) &&
            endOut.Epoch==1 && endOut.BatchId==7 && endOut.EndStep==300 &&
            endOut.Reason==PatternEndReason.OnHit && endOut.InFixed && endOut.EndMask==0b1011UL,"PatternEnd round-trips");
        var ewExtra=new NetDataWriter();ewExtra.Put(ew.Data,0,ew.Length);ewExtra.Put((byte)1);
        Check(!PatternCodec.TryReadEnd(new NetDataReader(ewExtra.Data,0,ewExtra.Length),out _),"PatternEnd rejects trailing byte");
        var ewBadReason=new NetDataWriter();ewBadReason.Put(ew.Data,0,ew.Length);ewBadReason.Data[16]=99;
        Check(!PatternCodec.TryReadEnd(new NetDataReader(ewBadReason.Data,0,ewBadReason.Length),out _),"PatternEnd rejects invalid reason");
    }

    // Tombstone, duplicate, stale epoch, Reset, and capacity eviction.
    {
        var tracker=new PatternStreamTracker(epoch:2,maxBatches:4);
        var endEarly=new PatternEndPacket(2,100,1,290,PatternEndReason.OnHit,true,0,0b0101UL);
        Check(tracker.ApplyEnd(endEarly,out var ended)==ApplyStatus.Accepted && ended==0b0101UL &&
            tracker.TombstoneCount==1 && tracker.ActiveBatchCount==0,"early PatternEnd writes tombstone");
        Check(tracker.ApplyEnd(endEarly,out var dupEnd)==ApplyStatus.Duplicate && dupEnd==0 &&
            tracker.DuplicateCount==1,"duplicate PatternEnd ignored");

        var startLate=new PatternStartPacket(2,1,100,2,1,50,257,PatternFlags.Uniform|PatternFlags.IsFinal,0,3,0b0111UL,
            5f,7.5f,-13f,-3.9f,10f,0.2025f,0.9f,0.02f,0f);
        Check(tracker.ApplyStart(startLate,out var live)==ApplyStatus.Accepted && live==0b0010UL &&
            tracker.LateSuppressedBits==2 && tracker.ActiveBatchCount==1,"tombstoned bits never revive on late start");
        var allDead=new PatternStartPacket(2,1,100,3,1,50,257,PatternFlags.Uniform|PatternFlags.IsFinal,0,2,0b0101UL,
            5f,7.5f,-13f,-3.9f,10f,0.2025f,0.9f,0.02f,0f);
        Check(tracker.ApplyStart(allDead,out var none)==ApplyStatus.Tombstoned && none==0,"fully tombstoned start rejected");
        var dupLive=new PatternStartPacket(2,1,100,4,1,50,257,PatternFlags.Uniform|PatternFlags.IsFinal,0,1,0b0010UL,
            5f,7.5f,-13f,-3.9f,10f,0.2025f,0.9f,0.02f,0f);
        Check(tracker.ApplyStart(dupLive,out none)==ApplyStatus.Duplicate && none==0,"duplicate PatternStart ignored");

        var staleStart=new PatternStartPacket(1,1,101,1,1,50,257,PatternFlags.Uniform|PatternFlags.IsFinal,0,1,1UL,
            5f,7.5f,-13f,-3.9f,10f,0.2025f,0.9f,0.02f,0f);
        var staleEnd=new PatternEndPacket(1,101,1,290,PatternEndReason.ClearStage,false,0,1UL);
        Check(tracker.ApplyStart(staleStart,out _)==ApplyStatus.StaleEpoch &&
            tracker.ApplyEnd(staleEnd,out _)==ApplyStatus.StaleEpoch && tracker.StaleCount==2,"stale epoch rejected");

        // Close batch 100 and fill beyond maxBatches=4 to verify oldest closed batch eviction.
        Check(tracker.ApplyEnd(new PatternEndPacket(2,100,4,295,PatternEndReason.OnHit,true,0,0b0010UL),out var closedBit)==ApplyStatus.Accepted &&
            closedBit==0b0010UL && tracker.ActiveBatchCount==0,"closing last active bit drops ActiveBatchCount");
        for(uint id=200;id<204;id++)
            Check(tracker.ApplyStart(new PatternStartPacket(2,1,id,1,1,50,300,PatternFlags.Uniform|PatternFlags.IsFinal,0,1,1UL,
                5f,7.5f,-13f,-3.9f,10f,0.2025f,0.9f,0.02f,0f),out _)==ApplyStatus.Accepted,"fill tracker up to capacity");
        Check(tracker.ActiveBatchCount==4 && tracker.TombstoneCount==0,"oldest closed batch evicted when full");

        tracker.Reset(3);
        Check(tracker.ActiveBatchCount==0 && tracker.TombstoneCount==0 && tracker.DuplicateCount==0 &&
            tracker.StaleCount==0 && tracker.LateSuppressedBits==0,"Reset clears all state and counters");
        Check(tracker.ApplyStart(new PatternStartPacket(2,1,100,1,1,50,257,PatternFlags.Uniform|PatternFlags.IsFinal,0,1,1UL,
            5f,7.5f,-13f,-3.9f,10f,0.2025f,0.9f,0.02f,0f),out _)==ApplyStatus.StaleEpoch,"post-Reset rejects prior epoch");
    }
}
#endif
// Phase 6 (§8.9) three pre-blocker unit assertions (compiled in both Release and THOIFNET_TEST).
{
    // Pre-blocker 1: first-battle LevelSelected.AAA / HeroFirstGrants barrier & cap clamp.
    var grants=new HeroFirstGrantBarrier();
    Check(grants.CanAssembleCombatActor,"P6-1 non-AAA first departure is unblocked");
    Check(grants.NoteSceneTransition(5001),"P6-1 scene transition outside first-battle AAA proceeds immediately");

    grants.BeginFirstBattle(epoch:4);
    Check(grants.PendingFirstGrants && !grants.CanAssembleCombatActor,
        "P6-1 BeginFirstBattle blocks combat assembly");
    // Native RealNextLevel synchronously triggers StartBattleScene before P1/P2 AAA grants run.
    Check(!grants.NoteSceneTransition(5001) && grants.DeferredBattleLevel==5001 &&
        !grants.CanAssembleCombatActor,
        "P6-1 synchronous StartBattleScene during AAA is deferred until both grants finish");
    grants.CompleteHostGrant();
    Check(grants.HostGrantDone && !grants.GuestGrantDone && !grants.CanAssembleCombatActor,
        "P6-1 host-only grant still blocks half-initialized P2 assembly");
    Check(grants.CompleteGuestGrant() && !grants.PendingFirstGrants &&
        grants.CanAssembleCombatActor && grants.DeferredBattleLevel==5001,
        "P6-1 guest grant completion releases deferred first-battle assembly");
    Check(!grants.CompleteGuestGrant(),"P6-1 duplicate guest grant completion is a no-op");

    // Aborted host grant (exception in P1 AAA) leaves guest grant rejected and assembly blocked.
    grants.BeginFirstBattle(epoch:5);
    Check(!grants.NoteSceneTransition(5002) && !grants.CompleteGuestGrant() &&
        !grants.CanAssembleCombatActor,
        "P6-1 aborted host grant cannot be bypassed by guest completion");
    grants.CompleteHostGrant();
    grants.Reset();
    Check(grants.CanAssembleCombatActor && !grants.HostGrantDone && !grants.CompleteGuestGrant() &&
        grants.DeferredBattleLevel==null,"P6-1 abort P2 clears deferred transition");
    Check(HeroFirstGrantBarrier.ClampHeroLevel(7,5,9)==5 &&
        HeroFirstGrantBarrier.ClampHeroLevel(7,9,4)==4 &&
        HeroFirstGrantBarrier.ClampHeroLevel(3,5,9)==3,
        "P6-1 synchronous level cap clamp matches native Min(levelCap, levelCap1)");
    grants.Reset();
    Check(!grants.PendingFirstGrants && !grants.HostGrantDone && !grants.GuestGrantDone &&
        grants.DeferredBattleLevel==null,"P6-1 Reset clears barrier state");

    // Pre-blocker 2: independent 7-item JieSuan_Temp.Calc math & payout isolation (no P1 static pollution).
    var baseInput=new HeroBreakdownInput(
        awardRowId:1, levelAward:100, hitTimesAward:50, noHitAward:40, noAttackAward:80, timeAward:60,
        hitMinus:0.25f, coinRate:1f, encounterCoinRate:1.5f, encounterAward:20,
        usedTime:39.9f, invTime:0f, totalTime:100f, multiplyingPower:1f);
    // Same remaining HP can come from 0 hits vs 3 hits (healed/revived): P1 and P2 compute independently.
    var p1Facts=new HeroBattleFacts { HitTimes=0, AllStageNoHit=1, AllStageNoKill=0, HeroPropAward=15, UsedDreamDiary=true, DelItemID=new[]{401} };
    var p2Facts=new HeroBattleFacts { HitTimes=3, AllStageNoHit=0, AllStageNoKill=0, HeroPropAward=7, UsedDreamDiary=false, DelItemID=new[]{402,403} };
    var p1Break=HeroRewardMath.ComputeBreakdown(in baseInput,p1Facts);
    var p2Break=HeroRewardMath.ComputeBreakdown(in baseInput,p2Facts);
    Check(p1Break.SequenceEqual(new[]{100,50,40,0,60,15,30}),"P6-2 P1 7-item breakdown (no-hit, <0.4 time)");
    Check(p2Break.SequenceEqual(new[]{100,12,0,0,60,7,30}),"P6-2 P2 7-item breakdown isolated from P1 HitTimes/NoHit/PropAward");

    // No-hit + no-kill mutual exclusion forces time ratio = 1 (0 time award).
    var owners=new HeroBattleFacts?[] {p1Facts,p2Facts};
    var binding=new HeroAwardBinding(HeroBattleFacts.ForOwner(owners,2),9,15,true);
    Check(binding.Installed==7 && binding.Finish(10,true,out var actorAward)==15 && actorAward==null &&
        p2Facts.HeroPropAward==10 && p1Facts.HeroPropAward==15,"P6-2 bound facts take priority and restore ambient");
    Check(binding.Finish(22,false,out actorAward)==15 && actorAward==null && p2Facts.HeroPropAward==10,
        "P6-2 failed A78 skips facts write-back and restores ambient");
    var synthetic=new HeroAwardBinding(p2Facts,9,15,false);
    Check(synthetic.Finish(12,true,out actorAward)==12 && actorAward==null && p2Facts.HeroPropAward==12,
        "P6-2 synthetic Calc consumes updated award until scope disposal");
    var actorBinding=new HeroAwardBinding(null,9,15,true);
    Check(actorBinding.Installed==9 && actorBinding.Finish(13,true,out actorAward)==15 && actorAward==13 &&
        actorBinding.Finish(99,false,out actorAward)==15 && actorAward==null,"P6-2 bound actor updates only on success");
    owners[1]=null;
    Check(HeroBattleFacts.ForOwner(owners,2)==null,"P6-2 missing guest facts never alias P1");
    var pacifist=new HeroBattleFacts { HitTimes=0, AllStageNoHit=1, AllStageNoKill=1, HeroPropAward=0 };
    var pacBreak=HeroRewardMath.ComputeBreakdown(in baseInput,pacifist);
    Check(pacBreak[2]==0 && pacBreak[3]==80 && pacBreak[4]==0,"P6-2 NoHit+NoKill grants NoAttack only and forces time ratio 1");

    // Strict time threshold checks at exact 0.4, 0.5, 0.6, 0.7, 0.8 boundaries.
    foreach(var (used,expectedTime) in new[]{(39.99f,60),(40.0f,48),(50.0f,36),(60.0f,24),(70.0f,12),(80.0f,0)})
    {
        var timed=new HeroBreakdownInput(1,100,50,40,80,60,0.25f,1f,1f,0,used,0f,100f,1f);
        Check(HeroRewardMath.ComputeBreakdown(in timed,new HeroBattleFacts())[4]==expectedTime,
            $"P6-2 strict time threshold used={used} -> {expectedTime}");
    }

    // Special award row id=15 uses (UsedTime - 22) / 380 instead of (UsedTime - Inv) / TotalTime.
    var row15Fast=new HeroBreakdownInput(15,100,50,40,80,100,0.25f,1f,1f,0,173.9f,99f,10f,1f);
    var row15Slow=new HeroBreakdownInput(15,100,50,40,80,100,0.25f,1f,1f,0,174.0f,0f,9999f,1f);
    Check(HeroRewardMath.ComputeBreakdown(in row15Fast,new HeroBattleFacts())[4]==100 &&
        HeroRewardMath.ComputeBreakdown(in row15Slow,new HeroBattleFacts())[4]==80,
        "P6-2 id=15 uses (UsedTime-22)/380 ignoring Inv/TotalTime");

    // HitTimes clamp at 0 (no negative score) and wallet payout under zero & fractional coin rates.
    var heavyHit=HeroRewardMath.ComputeBreakdown(in baseInput,new HeroBattleFacts { HitTimes=10 });
    Check(heavyHit[1]==0,"P6-2 HitTimes score clamps at 0");
    var zeroRate=HeroRewardMath.ComputeWalletPayout(new[]{100,50,0,0,0,0,0},1.5f,0f);
    Check(zeroRate==(225,0,0),"P6-2 zero coinRate skips CoinInner mutation");
    var fracRate=HeroRewardMath.ComputeWalletPayout(new[]{100,0,0,0,0,0,0},1.5f,1.3f);
    // amount=150, rawIncrement=(int)(150/1.3)=115, applied=(int)(115*1.3)=149
    Check(fracRate==(150,149,149),"P6-2 fractional coinRate matches double-truncation native CoinInner setter");

    // Pre-blocker 3: disconnect / partial-handover pair-save boundary prevents half-new / half-old merge.
    var boundary=new HeroPairBoundary();
    var activeBasis=new SettlementBasis();
    Check(HeroPairBoundary.CaptureSucceeded(boundary.DecideCapture(activeBasis,false,false,passive:false)),
        "P6-3 guest native save proceeds without host checkpoint");
    Check(HeroPairBoundary.CaptureSucceeded(boundary.DecideCapture(activeBasis,true,true,passive:false)),
        "P6-3 synchronized host write succeeds");
    foreach (var closed in new SettlementBasis?[] {null,new SettlementBasis {Ending=new HeroEnding()}})
    {
        Check(HeroPairBoundary.CaptureSucceeded(boundary.DecideCapture(closed,false,true,passive:true)) &&
            !HeroPairBoundary.CaptureSucceeded(boundary.DecideCapture(closed,true,true,passive:false)),
            "P6-3 closed basis permits camp return but blocks retry");
        Check(!HeroPairBoundary.CaptureSucceeded(boundary.DecideCapture(closed,false,true,passive:false)),
            "P6-3 closed host basis cannot advance a reward choice after abandon");
    }
    Check(boundary.AllowAutoCapture && boundary.ShouldCaptureOnClose() && boundary.AllowExplicitCapture(false),
        "P6-3 default synchronized boundary preserves 1.x capture semantics");
    boundary.BeginDualClientBattle("attempt-1");
    Check(!boundary.AllowAutoCapture && !boundary.ShouldCaptureOnClose() &&
        !boundary.AllowExplicitCapture(atomicHandover:false) &&
        !boundary.AllowExplicitCapture(atomicHandover:true),
        "P6-3 diverged dual-client battle blocks auto capture, close capture, and unsubmitted atomic commits");
    Check(!boundary.RecordPeerResult(1,"wrong-attempt") && !boundary.P1Submitted,
        "P6-3 stale attempt result is ignored");
    Check(!boundary.RecordPeerResult(1,"attempt-1") && boundary.P1Submitted && !boundary.BothSubmitted &&
        !boundary.ShouldCaptureOnClose() && !boundary.AllowExplicitCapture(atomicHandover:true),
        "P6-3 P1-only submission still blocks close capture and victory commit");

    Check(!boundary.AllowExplicitCapture(true) && !boundary.AllowExplicitCapture(false),
        "P6-3 CaptureHero blocks retry, non-victory Conclude and choices before both results");
    // End-to-end HeroPairStore check: simulate P1 live CoinTotal advancing while P2 stays pre-battle,
    // then disconnect -> QueueClose skips Capture and Finish settles strictly from synchronized battle basis.
    var p6Dir=Directory.CreateDirectory(Path.Combine(Path.GetTempPath(),"thoifnet-p6-"+Guid.NewGuid().ToString("N")));
    try
    {
        var p6A=Guid.NewGuid().ToString("N"); var p6B=Guid.NewGuid().ToString("N");
        var p6Store=new HeroPairStore(p6Dir.FullName,p6A,p6B);
        var p6Run=Guid.NewGuid().ToString("N");
        p6Store.Begin(p6Run,p6A,new[]{new HeroMeta {Coins=10},new HeroMeta {Coins=10}});
        var syncedBattle=new SettlementBasis {
            Run=p6Run, Authority=p6A, Phase="battle", Attempt="attempt-1", Level=1,
            Scores=new[]{new HeroScore {CoinTotal=50},new HeroScore {CoinTotal=50}}
        };
        p6Store.Checkpoint(syncedBattle,"depart/attempt-1");
        int preDisconnectRev=p6Store.Lines.Count;
        Check(!HeroPairBoundary.CaptureSucceeded(boundary.DecideCapture(p6Store.Current!.Open,true,true,passive:false)) &&
            !HeroPairBoundary.CaptureSucceeded(boundary.DecideCapture(p6Store.Current.Open,false,true,passive:true)),
            "P6-3 partial result blocks atomic and passive capture on open battle");

        // Simulate disconnect when P1 has new live CoinTotal=200 but P2 is still 50:
        // QueueClose checks boundary.ShouldCaptureOnClose() -> false, so no half-new Checkpoint is written.
        if(boundary.ShouldCaptureOnClose())
        {
            var mergedBad=new SettlementBasis {
                Run=p6Run, Authority=p6A, Phase="battle", Attempt="attempt-1", Level=1,
                Scores=new[]{new HeroScore {CoinTotal=200},new HeroScore {CoinTotal=50}}
            };
            p6Store.Checkpoint(mergedBad,"bad-half-merge");
        }
        p6Store.Finish(p6Run);
        var settled=p6Store.Current!.Final!;
        Check(p6Store.Lines.Count==preDisconnectRev+1 &&
            settled.Reason=="failure" &&
            settled.Basis.Scores[0].CoinTotal==50 && settled.Basis.Scores[1].CoinTotal==50 &&
            settled.Credits.SequenceEqual(new[]{1,1}) &&
            settled.Basis.Scores.All(s=>s.History.Length==1 && !s.History[0].First && s.History[0].Second),
            "P6-3 disconnect while diverged skips Capture and settles both peers from synchronized battle basis");
    }
    finally {p6Dir.Delete(true);}

    // Completing both submissions unlocks atomic commit and returns to synchronized state.
    Check(boundary.RecordPeerResult(2,"attempt-1") && boundary.BothSubmitted &&
        boundary.DecideCapture(new SettlementBasis(),true,true,passive:false)==HeroCaptureDecision.Write,
        "P6-3 receiving both P1 and P2 results unlocks atomic commit");
    boundary.MarkSynchronized();
    Check(!boundary.Diverged && boundary.AllowAutoCapture && boundary.ShouldCaptureOnClose(),
        "P6-3 MarkSynchronized restores synchronized boundary");
}
HeroHandoverChecks();
void BattleCameraChecks()
{
    var focus = new BattleFocus { BossX = 8, BossY = 3, MaxSize = 8,
        Left = -26, Right = 26, Bottom = -11, Top = 11, MinX = -19, MaxX = 19 };
    var w = new NetDataWriter();
    Protocol.WriteBattleFocus(w, focus);
    byte[] raw = w.CopyData();
    var reader = new NetDataReader(raw);
    Check(raw.Length == 45 && Protocol.ReadBattleFocus(reader).Equals(focus) && reader.EndOfData,
        "boss center, scene bounds and zoom limit in critical snapshot");
    for (int n = 0; n < raw.Length; n++)
        Reject(() => Protocol.ReadBattleFocus(new NetDataReader(raw[..n])), "truncated battle focus");
    Reject(() => Protocol.ReadBattleFocus(new NetDataReader(new byte[] { 2 })), "bad camera flag");
    foreach (var invalid in new[] { focus with { BossX = float.NaN }, focus with { MinX = 22 },
        focus with { Top = -12 }, focus with { Left = 28 }, focus with { MinY = 9 } })
    {
        w.Reset();
        Protocol.WriteBattleFocus(w,invalid);
        Reject(() => Protocol.ReadBattleFocus(new NetDataReader(w.CopyData())), "invalid arena geometry");
    }
    w.Reset();
    Protocol.WriteBattleFocus(w,default);
    Check(w.Length == 1 && !Protocol.ReadBattleFocus(new NetDataReader(w.CopyData())).Active,
        "no battle framing in camp or cinematics");

    foreach (var framing in new[] { default(BattleFocus), focus })
    {
        w.Reset();
        Protocol.WriteSnapshotHeader(w, 7, 51, 100, 3.25f, true, true);
        for (int i = 1; i <= 7; i++) w.Put((float)i);
        Protocol.WriteBattleFocus(w, framing);
        w.Put(-2.5f);
        for (int i = 8; i <= 13; i++) w.Put((float)i);
        var first = w.CopyData();
        var r = new NetDataReader(first);
        Check(Protocol.SnapshotCameraSize == 57 && first.Length == Protocol.SnapshotHeaderSize + (framing.Active ? 101 : 57) &&
            Protocol.ReadSnapshotHeader(r) == (7u, 51u, 100u, 3.25f, true, true) &&
            Enumerable.Range(1, 7).All(i => Protocol.Float(r) == i) && Protocol.ReadBattleFocus(r).Equals(framing) &&
            Protocol.Float(r) == -2.5f && Enumerable.Range(8, 6).All(i => Protocol.Float(r) == i) && r.EndOfData,
            "first fragment contains camera, conveyor and both anchors without continuations");
        if (!framing.Active)
            for (int n = 1; n <= sizeof(float); n++)
                Reject(() => Protocol.ReadSnapshotHeader(new NetDataReader(first[..^n])), "truncated critical camera body");
    }

    var host = new BattleCamera();
    var guest = new BattleCamera();
    const float aspect = 16f/9;
    host.Frame(focus, 4, 0, 5, aspect, 1f/60);
    guest.Frame(focus, -12, 0, 5, aspect, 1f/60);
    Check(host.X > guest.X && host.Size == 5 && guest.Size > 5 && guest.Size <= focus.MaxSize,
        "each player has a separate camera and only the far one needs a wider view");
    Check(Math.Abs(guest.X + 12) < guest.Size * aspect && Math.Abs(guest.X - 8) < guest.Size * aspect,
        "guest sees self and boss across the arena");
    var before = guest.Size;
    guest.Frame(focus, 4, 0, 5, aspect, 1f/60);
    Check(guest.Size < before && guest.Size > 5, "camera eases back after the gap closes");
    host.Frame(focus with { BossX = -9, BossY = 8 }, 4, -3, 5, aspect, 1f/60);
    Check(Math.Abs(host.X + 9) < host.Size * aspect && Math.Abs(host.X - 4) < host.Size * aspect &&
        Math.Abs(host.Y - 8) < host.Size && Math.Abs(host.Y + 3) < host.Size, "fast boss leap stays in frame");
    host.Frame(focus with { BossX = 25, MaxSize = 5 }, -20, 0, 5, aspect, 1f/60);
    Check(Math.Abs(host.X + 20) < host.Size * aspect && host.Size == 5, "unreachable boss never pushes player off screen");
    host.Frame(focus with { Left = -9, Right = 9, MinY = 2, MaxY = 2 }, 7, 0, 5, aspect, 1f/60);
    Check(Math.Abs(host.X) <= 9 - 5 * aspect + .001f && host.Y == 2, "camera respects arena and fixed height");
    var tracks = focus with { Bottom = -1, Top = 12, BossY = 15, BossX = 0 };
    host.Frame(tracks, 4, 0, 5, aspect, 1f/60, trackHeight:0);
    guest.Frame(tracks, -4, 0, 5, aspect, 1f/60, trackHeight:host.Y);
    Check(host.Y == 0 && guest.Y == 0 && host.X != guest.X && host.Size == 5,
        "factory tracks extend below the playable floor and keep individual horizontal follow");
    guest.Frame(tracks, -4, 8, 5, aspect, 1f/60, trackHeight:host.Y);
    Check(guest.Y > host.Y && 8 - guest.Y < guest.Size, "flying P2 stays visible above the lower track");
    host.Frame(tracks with { BossY = 3 }, 4, 0, 5, aspect, 1f/60);
    Check(host.Y >= tracks.Bottom + host.Size, "normal arena bounds resume after the track stage");
    // Aya's Slash restarts far across the arena between passes. Reversals
    // must not drag either camera directly to the new entry point.
    var sweeping = new BattleCamera();
    var wide = focus with { BossX = 0, BossY = 0, Left = -40, Right = 40, Bottom = -20, Top = 20 };
    const float dt = 1f/60;
    sweeping.Frame(wide, 0, 0, 5, aspect, dt, sweeping:true);
    bool stable = true;
    for (int i = 0; i < 60; i++)
    {
        var previous = sweeping;
        float side = i % 12 < 6 ? 1 : -1;
        sweeping.Frame(wide with { BossX = 24 * side, BossY = -10 * side }, 0, 0, 5, aspect, dt, sweeping:true);
        stable &= Math.Abs(sweeping.X - previous.X) <= sweeping.Size * aspect * dt + .001f &&
            Math.Abs(sweeping.Y - previous.Y) <= sweeping.Size * dt + .001f &&
            Math.Abs(sweeping.Size - previous.Size) < .25f;
    }
    Check(stable, "repeated slash entries limit pan and zoom even during direction changes");
    for (int i = 0; i < 120; i++)
        sweeping.Frame(wide with { BossX = 17 }, 0, 0, 5, aspect, dt, sweeping:true);
    Check(Math.Abs(sweeping.X) < sweeping.Size * aspect && Math.Abs(sweeping.X - 17) < sweeping.Size * aspect,
        "the sweep camera reacquires the boss when the attack settles");
    var paused = sweeping;
    sweeping.Frame(wide with { BossX = -24 }, 0, 0, 5, aspect, 0, sweeping:true);
    Check(Math.Abs(sweeping.X - paused.X) < .001f && Math.Abs(sweeping.Size - paused.Size) < .001f,
        "the sweep camera holds still during hit stop");
    sweeping.Frame(wide with { BossX = 24 }, -17, 0, 5, aspect, dt, sweeping:true);
    Check(Math.Abs(sweeping.X + 17) < sweeping.Size * aspect,
        "player safety still overrides the sweep camera's pan limit");

    Check(BattleCamera.Marker(.5f,.5f).Direction == 0 && BattleCamera.Marker(-.1f,.5f).Direction == 2 &&
        BattleCamera.Marker(1.1f,.5f).Direction == 4 && BattleCamera.Marker(.6f,1.5f).Direction == 1,
        "offscreen arrows follow the local viewport");
}

void FactoryTurretChecks()
{
    var buffer = new NetDataWriter();
    Protocol.WriteNodeHeader(buffer, 511, true, true, null);
    Check(buffer.Length == 2, "ordinary snapshot node header stays two bytes");
    foreach (float degrees in new[] { 0f, 23.87f, 179.99f, 180f, -179.99f, -45f, 315f, 721f })
        Protocol.WriteNodeHeader(buffer, 7, false, true, degrees);
    Check(buffer.Length == 2 + 8 * 4, "only a turret node adds two bytes");
    var reader = new NetDataReader(buffer.CopyData());
    var plain = Protocol.ReadNodeHeader(reader);
    Check(plain.Index == 511 && plain.Sparse && plain.PackedXY && !plain.TurretAngle.HasValue, "ordinary header flags preserved");
    foreach (float expected in new[] { 0f, 23.87f, 179.99f, -180f, -179.99f, -45f, -45f, 1f })
    {
        var node = Protocol.ReadNodeHeader(reader);
        Check(node.Index == 7 && !node.Sparse && node.PackedXY && node.TurretAngle is float actual &&
            Math.Abs(actual - expected) < .003f, "turret angle wraps to the signed half turn");
    }
    Check(reader.AvailableBytes == 0, "turret node headers do not shift the following data");
    buffer.Reset();
    Protocol.WriteNodeHeader(buffer, 1, true, false, 15);
    var truncated = buffer.CopyData()[..3];
    Reject(() => Protocol.ReadNodeHeader(new NetDataReader(truncated)), "truncated turret rotation");
    buffer.Reset();
    buffer.Put((ushort)(Protocol.TurretNode | 512));
    buffer.Put((ushort)0);
    Reject(() => Protocol.ReadNodeHeader(new NetDataReader(buffer.CopyData())), "turret node outside renderer limit");
}

void BossResultChecks()
{
    Check(Protocol.ReliableChannel(Message.Result) == Protocol.ControlChannel &&
        Protocol.ReliableChannel(Message.Presentation) == Protocol.ControlChannel &&
        Protocol.ReliableChannel(Message.PresentationDone) == Protocol.ControlChannel &&
        !Protocol.LatestOnly(Message.Result), "reason precedes the ordered Boss presentation");
    var packet = new NetDataWriter();
    foreach (uint epoch in new[] { 0u, 1u, 2u, uint.MaxValue - 1, uint.MaxValue })
    foreach (BossOutcome reason in Enum.GetValues<BossOutcome>())
    {
        packet.Reset();
        Protocol.WriteBossResult(packet, epoch, reason);
        var bytes = packet.CopyData();
        var reader = new NetDataReader(bytes);
        Check(bytes.Length == 5 && Protocol.ReadBossResult(reader, epoch, out var received) &&
            received == reason && reader.AvailableBytes == 0, "Boss result round trip " + reason);
        Check(!Protocol.ReadBossResult(new NetDataReader(bytes), unchecked(epoch + 1), out _) &&
            !Protocol.ReadBossResult(new NetDataReader(bytes), unchecked(epoch - 1), out _),
            "stale or future Boss result cannot settle the current attempt");
    }
    foreach (int length in new[] { 0, 1, 2, 3, 4, 6 })
        Reject(() => Protocol.ReadBossResult(new NetDataReader(new byte[length]), 0, out _), "Boss result length " + length);
    for (int value = 4; value <= byte.MaxValue; value++)
    {
        var bytes = new byte[] { 1, 0, 0, 0, (byte)value };
        Reject(() => Protocol.ReadBossResult(new NetDataReader(bytes), 1, out _), "unknown Boss outcome " + value);
    }
}

void HeroHandoverChecks()
{
    BattleCameraChecks();
    FactoryTurretChecks();
    BossResultChecks();
    Check(!InputEdgeDelivery.CampInputCurrent(0, 2, 2), "camp waits for the first applied input");
    Check(InputEdgeDelivery.CampInputCurrent(5, 5.1f, 5), "recent camp input stays local");
    Check(!InputEdgeDelivery.CampInputCurrent(5, 6.1f, 5), "new snapshots carrying a stale ACK do not extend local control");
    Check(InputEdgeDelivery.CampInputCurrent(6, 6.2f, 6.2f), "a fresh input ACK restores camp control");
    Check(Protocol.Version == 39 && Protocol.Key(Protocol.Version,"game","mod") != Protocol.Key(38,"game","mod"),
        "protocol 39 separates Boss failure reasons from the boolean result in 2.0.8");
    HashSet<(int,int,int,int)>? limit = null;
    Check(!HeroCombatModeGate.RequiresHostSimulation(102, 15, -1), "ordinary Hero loadout can use dual combat");
    Check(!HeroCombatModeGate.RequiresHostSimulation(103, 15, -1) &&
        HeroCombatModeGate.RequiresHostSimulation(103, 15, -1, lasersReady:false), "laser weapon requires beam resources");
    foreach (int spell in new[] { 2, 16, 10, 25, 13, 23 })
    {
        Check(!HeroCombatModeGate.RequiresHostSimulation(102, spell, -1) &&
            !HeroCombatModeGate.RequiresHostSimulation(102, 15, spell), "dual Q or E " + spell);
        Check(HeroCombatModeGate.RequiresHostSimulation(102, spell, -1, lasersReady:false) ==
            (spell is 2 or 16 or 13 or 23), "laser dependency " + spell);
        Check(HeroCombatModeGate.RequiresHostSimulation(102, 15, spell, suppliesReady:false) ==
            (spell is 10 or 25 or 13 or 23), "supply dependency " + spell);
    }
    HeroFallbackReason Gate(int level = 5001, int task = 10000, int award = 1, int extra = -1,
        bool first = true, bool ready = true, bool enabled = true, bool peerEnabled = true,
        bool encounter = false, bool loadout = false, HeroDlc dlc = HeroDlc.None) =>
        HeroCombatModeGate.Evaluate(level, task, award, extra, first, ready, enabled, peerEnabled, limit, encounter, loadout, dlc,
            award switch { 21 => 15000, 22 => 15001, _ => null });
    // Captured from both peers' native tables. The Unity probe still checks the live prefabs and exclusions.
    var routes = HeroEvidence.Native.RouteGate;
    Check(routes.Routes.Length == 22 && routes.Routes.Select(row => row[0]).Distinct().Count() == 22 &&
        routes.Types.Length == 6 && routes.ExcludedTasks.Length == routes.Types.Length, "native Hero table shape");
    for (int i = 0; i < routes.Types.Length; i++)
        Check(HeroCombatModeGate.MatchesEncounter(i, routes.Types[i]) &&
            !HeroCombatModeGate.MatchesEncounter(i, routes.Types[(i + 1) % routes.Types.Length]),
            "native encounter index and type " + i);
    foreach (var row in routes.Routes)
    {
        int award = row[0], task = row[1], level = row[2];
        var pack = level >= 5401 ? HeroDlc.MokouKaguya : level >= 5301 ? HeroDlc.Koishi : HeroDlc.None;
        for (int index = -1; index < routes.Types.Length; index++)
        {
            bool blocked = index >= 0 && routes.ExcludedTasks[index].Contains(task);
            var expected = blocked ? HeroFallbackReason.UnverifiedEncounter : HeroFallbackReason.None;
            Check(Gate(level, task, award, index, encounter:blocked, dlc:pack) == expected,
                $"native Hero route {level}, encounter {index}, expected {expected}");
            if (pack != HeroDlc.None)
                Check(Gate(level, task, award, index, encounter:blocked, dlc:HeroDlc.Third) == HeroFallbackReason.MissingDlc,
                    $"missing shared DLC for {level}, encounter {index}");
        }
        Check(Gate(level,task+1,award,dlc:pack) == HeroFallbackReason.UnverifiedRoute &&
            Gate(level,task,award+1,dlc:pack) == HeroFallbackReason.UnverifiedRoute &&
            Gate(level+1,task,award,dlc:pack) == HeroFallbackReason.UnverifiedRoute, "mismatched Hero route " + level);
    }
    foreach (var (level, task, award) in new[] { (5402,15001,21), (5403,15002,22) })
    {
        HeroFallbackReason DlcRoute(int? configured, HeroDlc pack = HeroDlc.MokouKaguya) =>
            HeroCombatModeGate.RouteStatus(level, task, award, -1, pack, configured);
        Check(DlcRoute(task) == HeroFallbackReason.None, "alternate native DLC task " + task);
        Check(DlcRoute(null) == HeroFallbackReason.UnverifiedRoute && DlcRoute(task - 1) == HeroFallbackReason.UnverifiedRoute,
            "DLC task must be present in the loaded award row");
        Check(DlcRoute(task, HeroDlc.None) == HeroFallbackReason.MissingDlc, "alternate routes still require shared DLC");
        Check(!HeroCombatModeGate.MatchesRoute(level + 1, task, award, task), "DLC task alone cannot select another arena");
    }
    Check(Gate()==HeroFallbackReason.None && Gate(first:false,ready:false)==HeroFallbackReason.None,"6A verified route");
    foreach (bool guestEnabled in new[] { false, true })
    {
        writer.Reset();
        string identity = Guid.NewGuid().ToString("N");
        const HeroDlc dlc = HeroDlc.Koishi | HeroDlc.Third;
        Protocol.WritePairHello(writer, identity, dlc, guestEnabled);
        var helloBytes = writer.CopyData();
        var hello = Protocol.ReadPairHello(new(helloBytes));
        Check(hello == (identity, dlc, guestEnabled), "PairHello preserves identity, DLC and Hero combat capability");
        foreach (bool hostEnabled in new[] { false, true })
            Check(Gate(enabled: hostEnabled, peerEnabled: hello.DualCombat) ==
                (hostEnabled && guestEnabled ? HeroFallbackReason.None : HeroFallbackReason.Disabled),
                "6A dual combat requires both peers to opt in");
        Reject(() => Protocol.ReadPairHello(new(helloBytes[..^1])), "truncated PairHello");
        Reject(() => Protocol.ReadPairHello(new(helloBytes.Append((byte)0).ToArray())), "trailing PairHello bytes");
        helloBytes[^2] = 2;
        Reject(() => Protocol.ReadPairHello(new(helloBytes)), "invalid PairHello capability");
    }
    Check(Gate(extra:-2)==HeroFallbackReason.ExtraEncounter && Gate(extra:6)==HeroFallbackReason.ExtraEncounter,
        "encounter range");
    limit = new() { (5001,10000,1,-1) };
    Check(Gate(extra:0)==HeroFallbackReason.ExtraEncounter && Gate(5002,10001,2)==HeroFallbackReason.UnverifiedRoute,
        "test override can still restrict production routes");
    limit = null;
    Check(Gate(extra:0)==HeroFallbackReason.None && Gate(encounter:true)==HeroFallbackReason.UnverifiedEncounter,"6A late encounter");
    Check(Gate(loadout:true)==HeroFallbackReason.UnverifiedLifelineOrLoadout,"6A loadout");
    Check(Gate(ready:false)==HeroFallbackReason.PendingFirstGrants,"6A grants");

    var attempt = Guid.NewGuid();
    var stale = Guid.NewGuid();
    var init = new HeroCombatInitPayload {
        Epoch=8, Attempt=attempt, PairRevision=12, Level=5001, TaskId=10, AwardIndex=2, CurData3=-1,
        Hp=3.5f, SnowflakeFragment=1, HeroLevel=4, HeroExp=1.25f, CoinInner=15, CoinTotal=90, UniqueIdIndex=150,
        HeroHpCap=12, HeroLevelCap=5, HeroLevelCap1=4,
        Knapsack=Enumerable.Range(1,120).Select(i=>new HeroPropRecord {
            Id=i<=2 ? 28 : 7, UniqueId=i, Times=2, Times1=3, MaxTimes=8 }).ToArray(),
        StartingSlots=new[]{new HeroPropRecord {Id=3, UniqueId=130, Times=1}},
        SpellCardUniqueIds=new[]{1,2}, CurEquipPropUniqueIds=new[]{3,4,0,-1},
        CurEquipSpellUniqueIds=new[]{1,1,130,-1}, CurseUniqueIds=new[]{5},
        HotIds=new[]{25}, AromaIds=new[]{11}, LifelineAvailable=true,
        HotPropIds=new[]{116,-1,117}, LockedAromaIds=new[]{15,12}, HealingDisabled=true, MinimumLevelThree=true,
        CoinRate=1.5f, FreeSpellChance=.25f, StageDeaths=2
    };
    var initBytes = HeroCombatInitCodec.Encode(init);
    {
        var caps = HeroCombatInitCodec.Decode(initBytes);
        Check(caps.HotPropIds.SequenceEqual(new[]{116,-1,117}) && caps.LockedAromaIds.SequenceEqual(new[]{15,12}) &&
            caps.HealingDisabled && caps.MinimumLevelThree && caps.CoinRate==1.5f && caps.FreeSpellChance==.25f &&
            caps.StageDeaths==2, "actual heat and locked fragrance effects are independent of menu selections");
        var invalidEffect = HeroCombatInitCodec.Decode(initBytes);
        invalidEffect.HotPropIds[1] = -2;
        Reject(()=>HeroCombatInitCodec.Encode(invalidEffect), "invalid empty heat item");
        invalidEffect.HotPropIds[1] = -1;
        invalidEffect.CoinRate = float.NaN;
        Reject(()=>HeroCombatInitCodec.Encode(invalidEffect), "invalid coin multiplier");
        Check(caps.HeroHpCap == 12 && caps.HeroLevelCap == 5 && caps.HeroLevelCap1 == 4 &&
            HeroFirstGrantBarrier.ClampHeroLevel(caps.HeroLevel, caps.HeroLevelCap, caps.HeroLevelCap1) == 4,
            "HeroCombatInit distinct native caps survive the level clamp");
        caps.HeroLevel = 1;
        caps.HeroLevelCap1 = 5;
        var firstLevel = HeroCombatInitCodec.Decode(HeroCombatInitCodec.Encode(caps));
        Check(HeroFirstGrantBarrier.ClampHeroLevel(firstLevel.HeroLevel, firstLevel.HeroLevelCap, firstLevel.HeroLevelCap1) == 1,
            "HeroCombatInit first battle level stays one");
        for (int missing = 1; missing <= 12; missing++)
            Reject(() => HeroCombatInitCodec.Decode(initBytes[..^missing]), "HeroCombatInit incomplete cap fields");
        foreach (int invalidHpCap in new[] { 0, 3, 101 })
        {
            var bad = (byte[])initBytes.Clone();
            BitConverter.GetBytes(invalidHpCap).CopyTo(bad, bad.Length - 12);
            Reject(() => HeroCombatInitCodec.Decode(bad), "cannot silently truncate P2 HP");
        }
        foreach (bool firstCap in new[] { true, false })
        foreach (int value in new[] { -1, 0, 3, 101, int.MaxValue })
        {
            var invalid = HeroCombatInitCodec.Decode(initBytes);
            if (firstCap) invalid.HeroLevelCap = value;
            else invalid.HeroLevelCap1 = value;
            Reject(() => HeroCombatInitCodec.Encode(invalid), "HeroCombatInit reject invalid cap or unsupported level");
            var wire = (byte[])initBytes.Clone();
            BitConverter.GetBytes(value).CopyTo(wire, wire.Length - (firstCap ? 8 : 4));
            Reject(() => HeroCombatInitCodec.Decode(wire), "HeroCombatInit reject invalid wire cap or unsupported level");
        }
    }
    {
        // Retry the same battle twice. Mutate each live copy, including the first,
        // so a coordinator that accidentally adopts a retry snapshot is observable.
        var rounds = new HeroRetryCoordinator();
        var remote = new HeroGuestCombatGate();
        var results = new HeroResultHandoverLatch();
        var initial = HeroCombatInitCodec.Decode(initBytes);
        initial.Epoch = 1;
        initial.Attempt = new Guid(1, 0, 0, new byte[8]);
        var original = HeroCombatInitCodec.Encode(initial);
        Check(rounds.Begin(1,initial.Attempt,initial), "6D first attempt");
        var live = initial;
        for (uint e = 1; e <= 3; e++)
        {
            var id = new Guid((int)e, 0, 0, new byte[8]);
            var previousId = new Guid((int)e-1, 0, 0, new byte[8]);
            if (e > 1)
            {
                Check(rounds.Request(e-1,previousId,HeroRetryCause.TeamDown,false,22,21,1,5001)
                    == HeroRetryDecision.Accepted && !rounds.GuestReady(e-1,previousId),
                    "6D retry immediately closes ready gate");
                Check(rounds.Restore(e) && remote.Retry(e) && !remote.CanApply(e-1,previousId),
                    "6D stop previous guest");
                Check(rounds.Restart(e,id,(int)e+11,out var fresh) && fresh != null,
                    "6D restore next attempt");
                live = fresh!;
                var expectedInit = HeroCombatInitCodec.Decode(original);
                expectedInit.Epoch = e;
                expectedInit.Attempt = id;
                expectedInit.PairRevision = (int)e+11;
                Check(HeroCombatInitCodec.Encode(live).SequenceEqual(HeroCombatInitCodec.Encode(expectedInit)),
                    "6D restore every original payload field except new identity and revision");
            }
            results.Reset(e,id);
            Check(rounds.Mode == HeroCombatMode.DualClient && !rounds.Begin(e,id,null) &&
                !rounds.GuestReady(e,id) && remote.Apply(e,id) &&
                remote.Advance(e,id,GuestCombatState.LocalP2Prepared), "6D mode locked until camp");
            if (e > 1)
            {
                var late = new HeroBattleResultPacket { Epoch=e-1, Attempt=previousId };
                var staleReady = HeroCombatWire.ReadReady(HeroCombatWire.WriteReady(e-1,previousId));
                late = HeroCombatWire.ReadResult(HeroCombatWire.WriteResult(late));
                Check(!rounds.Ready(staleReady.Epoch,staleReady.Attempt), "6D stale wire Ready");
                Check(!rounds.Ready(e-1,previousId) && !rounds.Ready(e,previousId) &&
                    !rounds.GuestReady(e,id) && results.Receive(late).Item1 == HeroHandoverStatus.Ignored &&
                    !results.P2Ready, "6D stale Ready and Result cannot open or settle the new attempt");
            }
            Check(rounds.Ready(e,id) && rounds.GuestReady(e,id) && !rounds.GuestReady(e-1,id) &&
                remote.Advance(e,id,GuestCombatState.Fighting) &&
                remote.Advance(e,id,GuestCombatState.ResultSent), "6D fresh guest only");
            live.Hp = e;
            live.Knapsack[0].Times1 = (int)e;
            live.CurEquipSpellUniqueIds[0] = -1;
        }
        Check(HeroRetryCoordinator.CanRetry(0,5202) && !HeroRetryCoordinator.CanRetry(-1,5202)
            && !HeroRetryCoordinator.CanRetry(0,5001), "6D final hidden-stage retry only");
    }
    foreach (bool firstDual in new[] { false, true })
    foreach (bool secondDual in new[] { false, true })
    {
        var rounds = new HeroRetryCoordinator();
        var guest = new HeroGuestCombatGate();
        var boundary = new HeroPairBoundary();
        var firstGrants = new HeroFirstGrantBarrier();
        var deaths = new HeroDualLifeState();
        var handoff = new HeroResultHandoverLatch();
        firstGrants.BeginFirstBattle(1);
        firstGrants.CompleteHostGrant();
        firstGrants.CompleteGuestGrant();
        for (int battle = 0; battle < 2; battle++)
        {
            bool dual = battle == 0 ? firstDual : secondDual;
            uint e = (uint)(battle*2+1);
            var payload = HeroCombatInitCodec.Decode(initBytes);
            payload.Epoch = e;
            payload.Attempt = new Guid((int)e,0,0,new byte[8]);
            var id = payload.Attempt;
            // Leave the feature enabled across both visits. The selected route decides the mode.
            int taskId = dual ? 10000 : 10001;
            var reason = Gate(task:taskId,first:battle==0,ready:firstGrants.GuestGrantDone);
            Check(firstGrants.NoteSceneTransition(5001) &&
                reason == (dual ? HeroFallbackReason.None : HeroFallbackReason.UnverifiedRoute),
                "6F second departure bypasses first grants");
            Check(rounds.Begin(e,id,dual ? payload : null) &&
                HeroDualLifeState.ExpectedHostActorCount(rounds.Mode==HeroCombatMode.DualClient,5001)==(dual?1:2),
                "6F battle actor count");
            if (dual)
            {
                boundary.BeginDualClientBattle(id.ToString("N"));
                handoff.Reset(e,id);
                Check(guest.Apply(e,id) && guest.Advance(e,id,GuestCombatState.LocalP2Prepared) &&
                    rounds.Ready(e,id) && guest.Advance(e,id,GuestCombatState.Fighting) &&
                    guest.Advance(e,id,GuestCombatState.ResultSent), "6F fresh P2 lifecycle");
                deaths.RecordDeath(false);
                boundary.RecordPeerResult(1,id.ToString("N"));
                Check(boundary.RecordPeerResult(2,id.ToString("N")), "6F both owners at reward");
                boundary.MarkSynchronized();
            }
            if (battle != 0) break;
            rounds.Reset();
            guest.Reset();
            handoff.Reset();
            deaths.Reset();
            firstGrants.Reset();
            boundary.Reset();
            Check(rounds.Phase==HeroRetryPhase.Idle && !rounds.GuestReady(e,id) &&
                handoff.Attempt==Guid.Empty && guest.State==GuestCombatState.None && !guest.Waiting &&
                !boundary.Diverged && boundary.ActiveAttempt=="" && !deaths.GuestDead && !deaths.HostDead &&
                !firstGrants.PendingFirstGrants && !firstGrants.GuestGrantDone &&
                HeroDualLifeState.ExpectedHostActorCount(firstDual,-1)==2,
                "6F reset in camp before next mode selection");
        }
    }
    {
        var loadout = HeroCombatInitCodec.Decode(initBytes);
        var slots = loadout.CurEquipSpellUniqueIds;
        slots[0] = slots[1] = -1;
        Check(HeroCombatInitCodec.Decode(HeroCombatInitCodec.Encode(loadout)).CurEquipSpellUniqueIds
            .SequenceEqual(new[]{-1,-1,130,-1}), "6F removed Secret Door leaves shooting slot intact");
        slots[0] = slots[1] = 2;
        Check(HeroCombatInitCodec.Decode(HeroCombatInitCodec.Encode(loadout)).CurEquipSpellUniqueIds
            .SequenceEqual(new[]{2,2,130,-1}), "6F replacement Secret Door keeps one instance across departure");
        slots[1] = -1;
        Reject(()=>HeroCombatInitCodec.Encode(loadout),"6F half-equipped reward cannot enter next battle");
    }
    {
        var coordinator = new HeroRetryCoordinator();
        var gate = new HeroGuestCombatGate();
        foreach (bool host in new[] {false, true})
        foreach (bool dual in new[] {false, true})
        {
            Check(HeroDualLifeState.SuppressNativeEnemy(host, dual, true) == (dual && !host) &&
                !HeroDualLifeState.SuppressNativeEnemy(host, dual, false), "6CD native only, preserve replicas");
            Check(HeroDualLifeState.BossHudOnly(host, dual, 0) == (dual && !host) &&
                !HeroDualLifeState.BossHudOnly(host, dual, -1), "6CD preserve local P2 HUD only in battle");
        }
        foreach (string method in new[] {"OnDestroy", "OnDisable", "OnRemove", "StopShoot", "OnRecycle"})
            Check(HeroDualLifeState.AllowGuestCleanup(true, method) &&
                !HeroDualLifeState.AllowGuestCleanup(false, method), "6CD P2 cleanup " + method);
        Check(!HeroDualLifeState.AllowGuestCleanup(true, "Update"), "6CD no simulation during teardown");
        Check(!HeroDualLifeState.GuestLocalSimulationAllowed(true, 5001, GuestCombatState.ResultSent) &&
            HeroDualLifeState.BossHudOnly(false, true, 5001), "6CD retain local HUD after result");
        Check(!HeroDualLifeState.GuestLocalSimulationAllowed(false, 5001, GuestCombatState.None) &&
            !HeroDualLifeState.SuppressNativeEnemy(false, false, true), "6CD preserve scene renderers until dual mode is agreed");
        var life = new HeroDualLifeState();
        foreach (bool hostFirst in new[] {true, false})
        {
            Check(!life.HostDead && !life.GuestDead && !life.TeamDown, "6CD fresh attempt");
            life.RecordDeath(hostFirst);
            life.RecordDeath(hostFirst);
            Check(life.HostDead == hostFirst && life.GuestDead != hostFirst && !life.TeamDown,
                "6CD duplicate single death does not end battle");
            life.RecordDeath(!hostFirst);
            Check(life.TeamDown, "6CD both peers down");
            life.Reset();
        }
        foreach (bool dual in new[] {true, false})
        foreach (int level in new[] {-1, 0, 5001})
        {
            bool battle = dual && level != -1;
            Check(HeroDualLifeState.ExpectedHostActorCount(dual, level) == (battle ? 1 : 2),
                "6CD host actor count");
            foreach (var state in Enum.GetValues<GuestCombatState>())
                Check(HeroDualLifeState.GuestLocalSimulationAllowed(dual, level, state) ==
                    (battle && state != GuestCombatState.None && state != GuestCombatState.ResultSent),
                    "6CD guest simulation " + state);
        }
        Check(HeroRetryCoordinator.CanRetry(1,5001) && !HeroRetryCoordinator.CanRetry(0,5001) &&
            HeroRetryCoordinator.CanRetry(0,5202) && !HeroRetryCoordinator.CanRetry(-1,5202),"6D retry limits");
        Check(!coordinator.Begin(7,attempt,init) && !coordinator.Begin(8,stale,init),
            "6D reject mismatched initial epoch and attempt");
        Check(coordinator.Begin(8,attempt,init) && !coordinator.Ready(7,attempt) &&
            !coordinator.Ready(8,stale) && coordinator.Ready(8,attempt),"6D initial ready");
        Check(gate.Apply(8,attempt) && !gate.Apply(8,attempt) &&
            !gate.Advance(8,attempt,GuestCombatState.Fighting),"6C init once before preparation");
        uint epoch = 8;
        Guid active = attempt;
        foreach (var cause in new[] {HeroRetryCause.Voluntary, HeroRetryCause.ForcedFailure, HeroRetryCause.TeamDown})
        {
            Check(coordinator.Request(epoch,active,cause,true,11,10,1,5001)==HeroRetryDecision.Rejected &&
                coordinator.Request(epoch,active,cause,false,10,10,1,5001)==HeroRetryDecision.Rejected &&
                coordinator.Request(epoch,active,cause,false,11,10,0,5001)==HeroRetryDecision.Rejected &&
                coordinator.Request(epoch-1,active,cause,false,11,10,1,5001)==HeroRetryDecision.Rejected &&
                coordinator.Request(epoch,stale,cause,false,11,10,1,5001)==HeroRetryDecision.Rejected,"6D rejected "+cause);
            Check(gate.Advance(epoch,active,GuestCombatState.LocalP2Prepared) &&
                gate.Advance(epoch,active,GuestCombatState.Fighting) &&
                gate.Advance(epoch,active,GuestCombatState.ResultSent) &&
                !gate.Advance(epoch,active,GuestCombatState.ResultSent),"6C single result");
            init.Knapsack[0].Times1 = 0;
            Check(coordinator.Request(epoch,active,cause,false,11,10,1,5001)==HeroRetryDecision.Accepted &&
                coordinator.Phase==HeroRetryPhase.StoppingOldRound && !coordinator.Begin(epoch,active,init),"6D stop "+cause);
            foreach (var duplicate in Enum.GetValues<HeroRetryCause>())
                Check(coordinator.Request(epoch,active,duplicate,false,11,10,1,5001)==HeroRetryDecision.AlreadyPending,
                    "6D coalesce "+duplicate);
            Guid next = Guid.NewGuid();
            Check(!coordinator.Restore(epoch) && coordinator.Restore(epoch+1) &&
                coordinator.Phase==HeroRetryPhase.RestoringSnapshots &&
                !coordinator.Restart(epoch+1,active,13,out _),"6D restore only fresh attempt");
            Check(coordinator.Restart(epoch+1,next,13,out var copy) && copy != null &&
                copy.Epoch==epoch+1 && copy.Attempt==next && copy.PairRevision==13 &&
                copy.Knapsack[0].Times1==3 && copy.Hp==3.5f && coordinator.Mode==HeroCombatMode.DualClient &&
                coordinator.Phase==HeroRetryPhase.AwaitingGuestReady,"6D immutable original");
            Check(coordinator.Request(epoch,active,cause,false,11,10,1,5001)==HeroRetryDecision.Rejected,
                "6D reject old attempt after restart");
            Check(coordinator.Request(epoch+1,next,cause,false,11,10,1,5001)==HeroRetryDecision.Rejected,
                "6D reject new retry while awaiting guest");
            copy!.Hp = 1;
            copy.Knapsack[0].Times1 = 1;
            Check(!gate.Retry(epoch) && gate.Retry(epoch+1) && gate.Waiting && gate.State==GuestCombatState.None &&
                !gate.Apply(epoch,active) && !gate.Apply(epoch+1,active) &&
                !gate.Advance(epoch,active,GuestCombatState.LocalP2Prepared) &&
                gate.Apply(epoch+1,next) && !gate.Waiting,"6C retry waits for fresh init");
            Check(!coordinator.Ready(epoch,active) && coordinator.Ready(epoch+1,next),"6D ready after restore");
            epoch++;
            active = next;
        }
        init.Knapsack[0].Times1 = 3;
        coordinator.Terminal();
        Check(coordinator.Request(epoch,active,HeroRetryCause.TeamDown,false,11,10,1,5001)==HeroRetryDecision.Rejected &&
            !coordinator.Begin(8,attempt,init),"6D terminal");
        coordinator.Reset();
        gate.Reset();
        Check(!gate.Waiting && gate.State==GuestCombatState.None && coordinator.Phase==HeroRetryPhase.Idle &&
            coordinator.Begin(8,attempt,null) &&
            coordinator.Request(8,attempt,HeroRetryCause.Voluntary,false,11,10,0,5202)==HeroRetryDecision.Accepted &&
            coordinator.Restore(9) && coordinator.Restart(9,stale,14,out var legacy) && legacy==null &&
            coordinator.Mode==HeroCombatMode.Legacy && coordinator.Phase==HeroRetryPhase.Active,"6D reset and legacy retry");
    }
    var readyBytes = HeroCombatWire.WriteReady(8,attempt);
    Check(readyBytes.Length==20 && HeroCombatWire.ReadReady(readyBytes)==(8u,attempt),"ready round trip");
    Reject(()=>HeroCombatWire.ReadReady(readyBytes[..^1]),"short ready");
    Reject(()=>HeroCombatWire.ReadReady(readyBytes.Append((byte)0).ToArray()),"long ready");
    Reject(()=>HeroCombatWire.ReadReady(new byte[20]),"empty ready attempt");
    var frames = HeroChunkAssembler.Split(initBytes);
    var receiver = new HeroChunkAssembler(8,attempt);
    HeroCombatInitPayload? receivedInit = null;
    for (ushort i=0; i<frames.Length; i++)
    {
        var frame = HeroCombatWire.WriteInitChunk(8,attempt,i,(ushort)frames.Length,frames[i]);
        Check(frame.Length+5<=Protocol.MaxDatagram,"chunk with envelope fits MTU");
        var part = HeroCombatWire.ReadInitChunk(frame);
        receivedInit = receiver.Add(part.Epoch,part.Attempt,part.Index,part.Total,part.Data);
        Reject(()=>HeroCombatWire.ReadInitChunk(frame[..^1]),"short chunk");
        Reject(()=>HeroCombatWire.ReadInitChunk(frame.Append((byte)0).ToArray()),"long chunk");
        frame[22]=0;
        Reject(()=>HeroCombatWire.ReadInitChunk(frame),"zero chunk count");
        frame[22]=HeroChunkAssembler.MaxChunks+1;
        Reject(()=>HeroCombatWire.ReadInitChunk(frame),"excess chunk count");
        frame[22]=1;
        frame[20]=1;
        Reject(()=>HeroCombatWire.ReadInitChunk(frame),"bad chunk index");
    }
    Check(receivedInit!=null && HeroCombatInitCodec.Encode(receivedInit).SequenceEqual(initBytes),"wire init round trip");
    Reject(()=>HeroCombatWire.WriteInitChunk(8,attempt,0,1,Array.Empty<byte>()),"empty chunk");
    Reject(()=>HeroCombatWire.WriteInitChunk(8,attempt,0,1,new byte[HeroChunkAssembler.ChunkSize+1]),"oversize chunk");
    var parts = HeroChunkAssembler.Split(initBytes);
    int total = parts.Length;
    Check(total>2 && parts.All(part=>part.Length<=Protocol.MaxDatagram-32),"6B bounded split");
    var assembler = new HeroChunkAssembler(8,attempt);
    Check(assembler.Add(7,attempt,0,total,parts[0])==null && assembler.Add(8,stale,0,total,parts[0])==null,"6B stale");
    Reject(()=>assembler.Add(8,attempt,total,total,parts[0]),"6B index");
    Reject(()=>assembler.Add(8,attempt,0,HeroChunkAssembler.MaxChunks+1,parts[0]),"6B total");
    for (int i=total-1;i>0;i--)
        Check(assembler.Add(8,attempt,i,total,parts[i])==null && assembler.Add(8,attempt,i,total,parts[i])==null,"6B partial retransmit");
    Reject(()=>assembler.Add(8,attempt,0,total+1,parts[0]),"6B mismatched total");
    var restored = assembler.Add(8,attempt,0,total,parts[0])!;
    Check(HeroCombatInitCodec.Encode(restored).SequenceEqual(initBytes) && restored.Knapsack[1].UniqueId==2 &&
        restored.CurEquipSpellUniqueIds.SequenceEqual(new[]{1,1,130,-1}) && restored.StartingSlots[0].Times==1,"6B round trip");
    Check(assembler.Add(8,attempt,0,total,parts[0])==null,"6B completion only once");
    Reject(()=>HeroCombatInitCodec.Decode(initBytes[..^1]),"6B truncated");
    Reject(()=>HeroCombatInitCodec.Decode(initBytes.Append((byte)0).ToArray()),"6B trailing");
    var broken = (byte[])initBytes.Clone();
    Array.Clear(broken,20+12*4+2+4,4); // header, scalar fields, count, first prop ID
    Reject(()=>HeroCombatInitCodec.Decode(broken),"6B zero UniqueID on wire");
    init.Knapsack[1].UniqueId=1;
    Reject(()=>HeroCombatInitCodec.Encode(init),"6B duplicate UniqueID");
    init.Knapsack[1].UniqueId=2;
    init.CurEquipSpellUniqueIds[1]=2;
    Reject(()=>HeroCombatInitCodec.Encode(init),"6B different copies of 28");
    init.CurEquipSpellUniqueIds[0]=-1;
    Reject(()=>HeroCombatInitCodec.Encode(init),"6B only second slot 28");
    init.CurEquipSpellUniqueIds[0]=2;
    init.CurseUniqueIds[0]=999;
    Reject(()=>HeroCombatInitCodec.Encode(init),"6B dangling curse");
    init.CurseUniqueIds[0]=5;
    init.Hp=float.NaN;
    Reject(()=>HeroCombatInitCodec.Encode(init),"6B NaN hp");

    var result = new HeroBattleResultPacket {
        Epoch=8, Attempt=attempt, FinalHp=2.5f, FinalFragment=2, FinalLevel=5, FinalExp=3.25f,
        LifelineAvailable=true, EquipSpellTimes1=new[]{1,2,3,4}, FinalCoinInner=5, FinalCoinTotal=90,
        Facts=new HeroBattleFacts { HitTimes=3, AllStageNoKill=1, HeroPropAward=17, UsedDreamDiary=true, DelItemID=new[]{15,16} }
    };
    var packet = HeroBattleResultCodec.Encode(result);
    var wireResult = HeroCombatWire.WriteResult(result);
    var timeoutLatch = new HeroResultHandoverLatch();
    timeoutLatch.Reset(8,attempt);
    timeoutLatch.Victory(8,attempt,HeroVictoryKind.Final);
    timeoutLatch.WaitForResult(10);
    double deadline = 10 + HeroResultHandoverLatch.PeerWaitSeconds;
    Check(!timeoutLatch.TakeTimeout(11, paused:true) && !timeoutLatch.TakeTimeout(31, paused:true) &&
        !timeoutLatch.TakeTimeout(31, paused:false), "pausing a pending hit preserves the result window");
    deadline += 20;
    Check(!timeoutLatch.TakeTimeout(deadline-0.01) && timeoutLatch.TakeTimeout(deadline) &&
        !timeoutLatch.TakeTimeout(deadline+1),"bounded P2 fallback fires once");
    Check(timeoutLatch.Receive(result)==(HeroHandoverStatus.ReadyToSettle,HeroVictoryKind.Final) &&
        timeoutLatch.Receive(HeroCombatWire.ReadResult(wireResult)).Item1==HeroHandoverStatus.Ignored,
        "host P2 fallback settles once and rejects late guest");
    timeoutLatch.Reset(8,attempt);
    timeoutLatch.Victory(8,attempt,HeroVictoryKind.Ordinary);
    timeoutLatch.WaitForResult(10);
    deadline = 10 + HeroResultHandoverLatch.PeerWaitSeconds;
    Check(timeoutLatch.Receive(result).Item1==HeroHandoverStatus.ReadyToSettle &&
        !timeoutLatch.TakeTimeout(deadline),"guest facts cancel timeout");
    timeoutLatch.Reset(9,stale);
    timeoutLatch.Victory(9,stale,HeroVictoryKind.Ordinary);
    Check(!timeoutLatch.TakeTimeout(deadline+1),"retry clears deadline");
    Check(HeroCombatWire.WriteResult(HeroCombatWire.ReadResult(wireResult)).SequenceEqual(packet),"wire result round trip");
    Reject(()=>HeroCombatWire.ReadResult(wireResult[..^1]),"short result");
    Reject(()=>HeroCombatWire.ReadResult(wireResult.Append((byte)0).ToArray()),"long result");
    foreach (bool hostFirst in new[]{true,false})
    {
        var handover = new HeroResultHandoverLatch();
        var pairBoundary = new HeroPairBoundary();
        string key = attempt.ToString("N");
        pairBoundary.BeginDualClientBattle(key);
        handover.Reset(8,attempt);
        var kind = hostFirst ? HeroVictoryKind.Ordinary : HeroVictoryKind.Final;
        foreach (int owner in hostFirst ? new[]{1,2} : new[]{2,1})
        {
            bool both = pairBoundary.RecordPeerResult(owner,key);
            var outcome = owner==1 ? handover.Victory(8,attempt,kind) : handover.Receive(HeroCombatWire.ReadResult(wireResult));
            Check(both==pairBoundary.AllowExplicitCapture(true) &&
                outcome==(both ? (HeroHandoverStatus.ReadyToSettle,kind) :
                    (HeroHandoverStatus.WaitingForPeer,HeroVictoryKind.None)),"handover owner "+owner);
            if (!both)
            {
                Check(!pairBoundary.ShouldCaptureOnClose(),"disconnect skips partial results");
                Check(pairBoundary.DecideCapture(new SettlementBasis(),true,true,false,true)==HeroCaptureDecision.Write &&
                    !pairBoundary.AllowExplicitCapture(false,true) && !pairBoundary.AllowExplicitCapture(true),
                    "only atomic saved scores may bypass missing peer");
            }
        }
        pairBoundary.MarkSynchronized();
        Check(pairBoundary.ShouldCaptureOnClose(),"capture restored after commit");
    }
    wireResult[36]=2;
    Reject(()=>HeroCombatWire.ReadResult(wireResult),"invalid result flag");
    var decoded = HeroBattleResultCodec.Decode(packet);
    Check(decoded.FinalCoinInner == 5 && decoded.FinalCoinTotal == 90 &&
        decoded.ValidWallet(15, 90) && decoded.ValidWallet(1, 86) &&
        !decoded.ValidWallet(15, 91) && !decoded.ValidWallet(4, 90),
        "P2 spell spending survives handover, total earnings cannot retreat or be bypassed");
    Reject(() => HeroBattleResultCodec.Decode(packet[..^9]), "protocol 33 result has no wallet or provisional flag");
    var provisional = HeroBattleResultCodec.Decode(packet);
    provisional.Provisional = true;
    Reject(()=>HeroBattleResultCodec.Encode(provisional), "a living player cannot send a death report");
    provisional.Dead = true;
    provisional.FinalHp = 0;
    var downedReport = HeroCombatWire.ReadResult(HeroCombatWire.WriteResult(provisional));
    var pending = new HeroResultHandoverLatch();
    pending.Reset(8,attempt);
    var deathBoundary = new HeroPairBoundary();
    deathBoundary.BeginDualClientBattle(attempt.ToString("N"));
    Check(downedReport.Provisional && pending.Receive(downedReport).Item1 == HeroHandoverStatus.WaitingForPeer &&
        !deathBoundary.RecordPeerResult(2,attempt.ToString("N")) && pending.ReleaseDeadGuest(downedReport, deathBoundary) &&
        !deathBoundary.P2Submitted, "retire a staged death before asking for final progression");
    provisional.Provisional = false;
    provisional.FinalExp += 5;
    Check(pending.Victory(8,attempt,HeroVictoryKind.Ordinary).Item1 == HeroHandoverStatus.WaitingForPeer &&
        pending.Receive(downedReport).Item1 == HeroHandoverStatus.Ignored &&
        pending.Receive(provisional).Item1 == HeroHandoverStatus.ReadyToSettle, "only final downed progression can settle");
    foreach (int offset in new[] { 8, 4 })
    {
        var bad = (byte[])packet.Clone();
        BitConverter.GetBytes(-1).CopyTo(bad, bad.Length - offset);
        Reject(() => HeroBattleResultCodec.Decode(bad), "negative P2 wallet");
    }
    Check(HeroBattleResultCodec.Encode(decoded).SequenceEqual(packet) && decoded.Facts.UsedDreamDiary &&
        decoded.Facts.DelItemID.SequenceEqual(new[]{15,16}) && decoded.FinalExp==3.25f,"6E round trip");
    Reject(()=>HeroBattleResultCodec.Decode(packet[..^1]),"6E truncated");
    Reject(()=>HeroBattleResultCodec.Decode(packet.Append((byte)0).ToArray()),"6E trailing");
    packet[36]=2;
    Reject(()=>HeroBattleResultCodec.Decode(packet),"6E invalid flag");
    result.FinalExp=float.PositiveInfinity;
    Reject(()=>HeroBattleResultCodec.Encode(result),"6E infinite exp");
    result.FinalExp=0;
    result.EquipSpellTimes1=new int[3];
    Reject(()=>HeroBattleResultCodec.Encode(result),"6E spell count");
    var latch = new HeroResultHandoverLatch();
    latch.Reset(8,attempt);
    Check(latch.Victory(8,attempt,HeroVictoryKind.Ordinary)==(HeroHandoverStatus.WaitingForPeer,HeroVictoryKind.None) &&
        latch.PendingVictoryKind==HeroVictoryKind.Ordinary,"6E pending victory");
    Check(latch.Receive(new HeroBattleResultPacket {Epoch=7,Attempt=attempt}).Item1==HeroHandoverStatus.Ignored &&
        latch.Receive(new HeroBattleResultPacket {Epoch=8,Attempt=stale}).Item1==HeroHandoverStatus.Ignored &&
        !latch.P2Ready,"6E stale facts");
    Check(latch.Receive(decoded)==(HeroHandoverStatus.ReadyToSettle,HeroVictoryKind.Ordinary) &&
        latch.Receive(decoded).Item1==HeroHandoverStatus.Ignored &&
        latch.Victory(8,attempt,HeroVictoryKind.Final).Item1==HeroHandoverStatus.Ignored,"6E re-drive only once");
    latch.Reset(9,stale);
    Check(!latch.P1Ready && latch.Receive(decoded).Item1==HeroHandoverStatus.Ignored,"6E retry");
    decoded.Epoch=9;
    decoded.Attempt=stale;
    Check(latch.Receive(decoded).Item1==HeroHandoverStatus.WaitingForPeer &&
        latch.Victory(9,stale,HeroVictoryKind.Final)==(HeroHandoverStatus.ReadyToSettle,HeroVictoryKind.Final),"6E early facts final");
    latch.Reset();
    Check(!latch.P1Ready && !latch.P2Ready && latch.PendingVictoryKind==HeroVictoryKind.None &&
        latch.Receive(decoded).Item1==HeroHandoverStatus.Ignored,"6E leave");
}
if(args is not ["--protocol-only"]) CheckTerminalRecovery();
Console.WriteLine("PASS: "+assertions+" assertions");

// Phase 6E/6G. Keep these fixtures independent of Unity, game saves and peer timing.
void CheckTerminalRecovery()
{
    const string first = "10000000000000000000000000000001";
    const string second = "20000000000000000000000000000002";
    const string run = "30000000000000000000000000000003";
    const string attempt = "40000000000000000000000000000004";
    var id = Guid.ParseExact(attempt,"N");
    var reply = new HeroBattleResultPacket { Epoch=7, Attempt=id, FinalHp=1 };
    reply = HeroCombatWire.ReadResult(HeroCombatWire.WriteResult(reply));
    foreach (bool hostFirst in new[] {true,false})
    {
        var handover = new HeroResultHandoverLatch();
        handover.Reset(7,id);
        var waiting = hostFirst ? handover.Victory(7,id,HeroVictoryKind.Final) : handover.Receive(reply);
        var settled = hostFirst ? handover.Receive(reply) : handover.Victory(7,id,HeroVictoryKind.Final);
        Check(waiting.Item1==HeroHandoverStatus.WaitingForPeer &&
            settled==(HeroHandoverStatus.ReadyToSettle,HeroVictoryKind.Final) &&
            handover.TryDecide() && !handover.TryDecide() &&
            handover.Receive(reply).Item1==HeroHandoverStatus.Ignored &&
            handover.Victory(7,id,HeroVictoryKind.Final).Item1==HeroHandoverStatus.Ignored,
            "6E final settles once in either arrival order");
    }

    var root = Directory.CreateTempSubdirectory("thoifnet-6g-");
    string Folder(string name) => Directory.CreateDirectory(Path.Combine(root.FullName,name)).FullName;
    HeroPairStore Open(string name) => new HeroPairStore(Folder(name),first,second);
    HeroPairStore Begin(string name)
    {
        var store = Open(name);
        store.Begin(run,first,new[]
        {
            new HeroMeta { Coins=10, MaxDifficulty=2, Owned=new[]{90} },
            new HeroMeta { Coins=20, MaxDifficulty=4, Hots=new[]{5} }
        });
        return store;
    }
    SettlementBasis Battle() => new SettlementBasis {
        Run=run, Authority=first, Phase="battle", Level=16, Attempt=attempt,
        Scores=new[]{new HeroScore {CoinTotal=149}, new HeroScore {CoinTotal=251}}
    };
    void ExpectWriteFailure(Action write,string name)
    {
        try { write(); }
        catch (IOException) { Check(true,name); return; }
        throw new Exception("FAIL: "+name+" was accepted");
    }

    try
    {
        foreach (string reason in new[] {"failure","abandon"})
        {
            var store = Begin(reason);
            var pending = new HeroResultHandoverLatch();
            pending.Reset(7,id);
            Check(pending.Victory(7,id,HeroVictoryKind.Final).Item1==HeroHandoverStatus.WaitingForPeer,
                "6E pending final before "+reason);
            pending.WaitForResult(0);
            var basis = reason=="failure" ? Battle() : new SettlementBasis { Run=run, Authority=first };
            Check(pending.TryDecide() && pending.Decided && !pending.TryDecide() &&
                pending.PendingVictoryKind==HeroVictoryKind.None && !pending.P1Ready &&
                pending.Receive(reply).Item1==HeroHandoverStatus.Ignored && !pending.P2Ready,
                "6E cancel pending Result on "+reason);
            Check(!pending.TakeTimeout(10),"6E terminal cancels peer deadline");
            basis.Ending = new HeroEnding { Reason=reason };
            store.Checkpoint(basis,"decide/"+run);
            store.Checkpoint(Battle(),"late/"+run);
            store.Finish(run);
            Check(store.Current.Final.Reason==reason && store.Lines.Count==3 && !store.Applied("late/"+run),
                "6E committed decision survives late checkpoint");
        }

        var winner = Begin("winner");
        var victory = Battle();
        victory.Scores[0].History = new[] {
            new HeroGrade {Level=1, BaseAward=3, First=true, NoHitAward=4, NoAttackAward=99},
            new HeroGrade {Level=16, BaseAward=8, First=true, Second=true, NoHitAward=99, NoAttackAward=6}
        };
        victory.Scores[1].History = new[] {
            new HeroGrade {Level=1, BaseAward=3},
            new HeroGrade {Level=16, BaseAward=8, First=true, NoHitAward=4}
        };
        victory.Ending = new HeroEnding { Reason="victory", Difficulty=2, Heat=new[] {
            new HeroHeat {Id=5, First=new[]{true,false}, FirstAward=12, RepeatAward=3, Items=new[]{90,91}}
        }};
        winner.Checkpoint(victory,"decide/"+run);
        // Credits are 149/50 + (3+4) + (8+6) + 12 and 251/50 + 3 + (8+4) + 3.
        Check(winner.Current.Pending.Credits.SequenceEqual(new[]{35,23}) &&
            winner.Current.Players.Select(p=>p.Coins).SequenceEqual(new[]{10,20}), "6G decide precedes credit");
        var swapped = new HeroPairStore(Folder("swap"),second,first);
        swapped.Adopt(0,winner.Lines,winner.Head);
        swapped.Finish(run);
        var result = swapped.Current;
        Check(result.Final.Credits.SequenceEqual(new[]{35,23}) &&
            result.Players.Select(p=>p.Coins).SequenceEqual(new[]{45,43}) &&
            result.Players.Select(p=>p.MaxDifficulty).SequenceEqual(new[]{3,4}) &&
            result.Players.All(p=>p.Completions==1 && p.Clears==1 && p.Hots.SequenceEqual(new[]{5})) &&
            result.Players[0].Owned.SequenceEqual(new[]{90,91}) && result.Players[1].Owned.Length==0,
            "6G victory grades, heat, grants and difficulty by original owner after host swap");
        var meta = result.Players.Select(p=>p.Copy()).ToArray();
        meta[1].Teaching = HeroTeaching.Settlement;
        swapped.SaveFinalTeaching(meta);
        var endAndTeaching = swapped.Lines.Skip(2).ToArray();
        winner.Adopt(2,endAndTeaching,swapped.Head);
        winner.Adopt(2,endAndTeaching,swapped.Head); // Lost PairAck.
        var reloaded = Open("winner");
        reloaded.Finish(run);
        Check(reloaded.Applied("end/"+run) && reloaded.Current.Operation=="progress/"+run+"/4" &&
            reloaded.Current.Final.Basis.Run==run && reloaded.Current.Players[1].Teaching==HeroTeaching.Settlement &&
            reloaded.Current.Players.Select(p=>p.Coins).SequenceEqual(new[]{45,43}) &&
            reloaded.Lines.SequenceEqual(swapped.Lines), "6G final teaching replay never credits twice");

        foreach (string cut in new[] {"battle","choice","notice","camp"})
        {
            var store = Begin(cut);
            store.Checkpoint(Battle(),"depart/"+attempt);
            var boundary = new HeroPairBoundary();
            boundary.BeginDualClientBattle(attempt);
            boundary.RecordPeerResult(1,attempt);
            Check(!boundary.ShouldCaptureOnClose() && !boundary.BothSubmitted,
                "6G divergent P1 alone cannot contribute a live score");
            if (cut!="battle")
            {
                boundary.RecordPeerResult(2,attempt);
                var reward = Battle();
                reward.Phase = "reward";
                reward.Rewards = new[]{new BattleReward {Wallet=10}, new BattleReward {Wallet=20}};
                foreach (var score in reward.Scores)
                    score.History = new[]{new HeroGrade {Level=16,BaseAward=8}};
                store.Checkpoint(reward,"win/"+attempt);
                boundary.MarkSynchronized();
                void Choose(int owner,int wallet,int total)
                {
                    reward.Rewards[owner] = new BattleReward {Choice=-1, Step=1, Wallet=wallet,
                        Notices=new[]{new BattleNotice {Text=30011}}};
                    reward.Scores[owner].CoinTotal = total;
                    var players = store.Current.Players.Select(p=>p.Copy()).ToArray();
                    players[owner].Strength++;
                    store.Checkpoint(reward,$"choice/{attempt}/{owner}/1",players);
                }
                Choose(0,45,200);
                if (cut!="choice")
                {
                    Choose(1,60,300);
                    for (int owner=0; owner<2; owner++)
                    {
                        reward.Rewards[owner].Notices = Array.Empty<BattleNotice>();
                        store.Checkpoint(reward,$"notice/{attempt}/{owner}/1");
                    }
                    if (cut=="camp")
                    {
                        reward.Phase = "camp";
                        store.Checkpoint(reward,"camp/"+run);
                    }
                }
            }
            var recovered = new HeroPairStore(Folder(cut),second,first);
            var before = recovered.Lines.Count;
            recovered.Finish(run);
            recovered.Finish(run);
            var final = recovered.Current.Final;
            Check(recovered.Lines.Count==before+1 && final.Basis.Run==run &&
                final.Basis.Phase==(cut is "choice" or "notice" ? "reward" : cut),
                "6G single recovery after "+cut);
            if (cut=="battle")
            {
                Check(final.Reason=="failure" && final.Credits.SequenceEqual(new[]{2,5}) &&
                    final.Basis.Scores.All(s=>s.History is [{Level:16,First:false,Second:true,Reward:0}]),
                    "6G synchronized battle failure appends exactly one zero grade per owner");
                continue;
            }
            bool both = cut!="choice";
            var offers = final.Basis.Rewards;
            Check(final.Reason=="abandon" && final.Credits.SequenceEqual(new[]{12,both?14:13}) &&
                final.Basis.Scores.All(s=>s.History is [{Level:16,Reward:8}]) &&
                recovered.Current.Players.Select(p=>p.Strength).SequenceEqual(new[]{1,both?1:0}) &&
                offers[0].Wallet==45 && offers[1].Wallet==(both?60:20) && offers[1].Choice==(both?-1:-2) &&
                (!both || offers.All(r=>r.Notices.Length==0)), "6G committed choices only after "+cut);
        }

        var disk = Begin("disk");
        var oldIndex = File.ReadAllText(disk.FilePath);
        var stale = Open("disk");
        var asyncWriter = new HeroPairStore(Folder("disk"),second,first,background:true);
        disk.Trade("new",first,7,0,null);
        var newestIndex = File.ReadAllText(disk.FilePath);
        var backup = File.ReadAllText(disk.FilePath+".bak");
        ExpectWriteFailure(()=>stale.Trade("stale",second,100,0,null),"6G stale disk head");
        asyncWriter.Trade("queued",second,200,0,null);
        ExpectWriteFailure(()=>asyncWriter.PendingWrite.GetAwaiter().GetResult(),"6G background persist failure");
        Check(stale.Lines.Count==1 && !stale.Applied("trade/stale") && asyncWriter.DurableRevision==1 &&
            File.ReadAllText(disk.FilePath)==newestIndex && File.ReadAllText(disk.FilePath+".bak")==backup,
            "6G failed writes never publish or acknowledge the speculative revision");

        // Recreate the gap between publishing a real segment and replacing the index.
        var orphan = Begin("orphan");
        var newPart = File.ReadAllLines(disk.FilePath)[2];
        File.Copy(Path.Combine(disk.PartsPath,newPart),Path.Combine(orphan.PartsPath,newPart));
        var indexed = Open("orphan");
        Check(File.ReadAllText(indexed.FilePath)==oldIndex && indexed.Head==stale.Head &&
            !indexed.Applied("trade/new"), "6G unindexed segment is invisible");
        indexed.Adopt(1,disk.Lines.Skip(1).ToArray(),disk.Head);
        Check(Open("orphan").Head==disk.Head, "6G prefix adoption reuses verified orphan segment");

        var fork = Begin("fork");
        fork.Trade("other",second,1,0,null);
        var foreignIndex = File.ReadAllText(fork.FilePath);
        Reject(()=>fork.Adopt(0,disk.Lines,disk.Head),"6G conflicting host history");
        Reject(()=>disk.Adopt(1,fork.Lines.Skip(1).ToArray(),fork.Head),"6G conflicting guest history");
        Check(File.ReadAllText(fork.FilePath)==foreignIndex && File.ReadAllText(disk.FilePath)==newestIndex &&
            Open("fork").Head==fork.Head && Open("disk").Head==disk.Head, "6G both forks retained");

        // A valid digest can still select a segment from the wrong revision.
        var wrongPart = newestIndex.Replace(newPart,File.ReadAllLines(disk.FilePath+".bak")[2]);
        File.WriteAllText(disk.FilePath,wrongPart);
        Reject(()=>Open("disk"),"6G primary points to stale segment");
        ExpectWriteFailure(()=>disk.Finish(run),"6G same head with stale segment");
        Check(File.ReadAllText(disk.FilePath)==wrongPart && File.ReadAllText(disk.FilePath+".bak")==backup &&
            !disk.Applied("end/"+run), "6G stale segment cannot replace good backup");

        var damaged = newestIndex+"extra\n";
        File.WriteAllText(disk.FilePath,damaged);
        Reject(()=>Open("disk"),"6G corrupt primary must not fall back");
        ExpectWriteFailure(()=>disk.Finish(run),"6G live writer rejects damaged index with same head");
        Check(File.ReadAllText(disk.FilePath)==damaged && File.ReadAllText(disk.FilePath+".bak")==backup &&
            !disk.Applied("end/"+run), "6G failed publication preserves both files");
        File.Move(disk.FilePath,disk.FilePath+".damaged");
        Directory.Move(disk.PartsPath,disk.PartsPath+".unavailable");
        var restored = Open("disk");
        Check(restored.Head==stale.Head && restored.Lines.Count==1, "6G missing primary uses independent backup");
        restored.Finish(run);
        Check(Open("disk").Head==restored.Head && File.ReadAllText(disk.FilePath+".bak")==backup,
            "6G recovered prefix republishes without changing backup");
    }
    finally
    {
        if (root.Parent?.FullName!=Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())) ||
            !root.Name.StartsWith("thoifnet-6g-",StringComparison.Ordinal) ||
            root.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
            root.EnumerateFileSystemInfos("*",SearchOption.AllDirectories).Any(f=>f.Attributes.HasFlag(FileAttributes.ReparsePoint)))
            throw new IOException("Unexpected 6G test directory: "+root.FullName);
        root.Delete(true);
    }
}

internal sealed record HeroRouteTable(int[][] Routes, int[] Types, int[][] ExcludedTasks);
internal sealed record RecordedAroma(int Owner, int Id);
internal sealed record RecordedEffectSet(int Set, int Heat, int ContractOwner, int Curse, RecordedAroma[] Aromas);
internal sealed record RecordedRoute(string Variant, string[] Events);

internal sealed record RecordedRows(int[] Passed, int[] Empty, object[] Skipped);
internal sealed record RecordedCatalog(RecordedRows Aromas, RecordedRows Heat);
internal sealed record HeroEvidence(HeroRouteTable RouteGate, RecordedEffectSet[] EffectSets, RecordedRoute[] HeroRoutes,
    RecordedCatalog Catalog)
{
    internal static readonly HeroEvidence Native = Newtonsoft.Json.JsonConvert.DeserializeObject<HeroEvidence>(
        File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "hero-1.0.99.json")));
}
