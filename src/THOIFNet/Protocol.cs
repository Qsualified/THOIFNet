using System;
using System.IO;
using System.Text;
using LiteNetLib;
using LiteNetLib.Utils;

namespace THOIFNet;

[Flags]
internal enum HeroRules : byte { None=0, Challenge=1, Dlc=2 }

[Flags]
internal enum HeroDlc : byte { None=0, Koishi=1, MokouKaguya=2, Third=4 }

internal enum BossOutcome : byte { TeamDown, Victory, FactoryBomb, ObjectiveFailed }


internal enum Message : byte { Begin=1, Ready=2, Input=3, Spawn=4, Despawn=5, Snapshot=6, Result=7, Leave=8, Pause=9, Visual=10, Environment=12, InputEdges=13, InputAck=14, Action=15, PlayerState=16, Loadout=17, Lobby=18, EquipmentReady=19, Music=20, Prepare=21, CombatTip=22, EffectState=23, TestCue=24, PlayerBeam=25, EnvironmentSprite=26, PreparationBack=27, Presentation=28, PresentationDone=29, PauseRequest=30, RestartRequest=31, BeginHero=32, HeroReturned=33, EndHero=34, PairHello=35, PairOffer=36, PairFetch=37, PairRecord=38, PairEnd=39, PairAck=40, CampAction=41, CampState=42, HeroScene=43, HeroIntro=46, RewardChoice=47, TradeAction=48, TradeState=49, HeroRetry=50, HeroTerminal=51, HeroEncounterTip=52, HeroTeaching=54, CampSceneNodes=55, ActionResult=57, LobbyReady=58, LobbyState=59, CompassInvite=60, CompassAnswer=61, HeroToBoss=62, BossToHero=63, HeroViewDelta=64, HeroViewMotion=65, HudValues=66, HudAppearance=67, TestHudPositions=68, Practice=69,
    HeroCombatInit=70, HeroCombatReady=71, HeroCombatResult=72, HeroCombatPose=73, HeroCombatSync=74
#if THOIFNET_TEST
    , MovementControl=75, MovementPose=76, PatternStart=77, PatternEnd=78, ClownpieceDerived=79, ClownpieceProxy=80
#endif
}
internal enum EntityKind : byte { Player=1, Boss=2, Bullet=3, Effect=4, Hazard=5, Equipment=6, BattleVisual=7, CampObject=8, HeroEncounter=9 }

internal readonly struct InputSample
{
    internal readonly uint Sequence;
    internal readonly ushort Buttons;
    internal readonly float MouseX,MouseY;
    internal readonly short MoveX, MoveY, DpadX, DpadY, AimX, AimY;
    internal InputSample(uint sequence, ushort buttons, short mx, short my, short dx, short dy, short ax, short ay,float mouseX,float mouseY)
    {
        Sequence=sequence; Buttons=buttons; MoveX=mx; MoveY=my; DpadX=dx; DpadY=dy; AimX=ax; AimY=ay; MouseX=mouseX; MouseY=mouseY;
    }
}

internal struct SnapshotPose
{
    internal float X,Y,Z,Qx,Qy,Qz,Qw,AnimationTime,ScaleX,ScaleY,ScaleZ;
    internal uint Color;
    internal ushort AnimationId;
    internal byte Flags,Particles;
}
internal struct BeamState
{
    internal SnapshotPose Pose;
    internal byte Phase;
    internal float HitX,HitY,HitZ;
}
internal readonly struct HeroViewMotion
{
    internal readonly float ParticleRate,TutorialScale,TutorialBackground;
    internal readonly byte DefeatAlpha,SceneAlpha,SelectionAlpha,TutorialAlpha,DialogueAlpha;
    internal HeroViewMotion(float rate,byte defeat,byte scene,byte selection,float scale,float background,byte tutorial,byte dialogue)
    {
        ParticleRate=rate;DefeatAlpha=defeat;SceneAlpha=scene;SelectionAlpha=selection;
        TutorialScale=scale;TutorialBackground=background;TutorialAlpha=tutorial;DialogueAlpha=dialogue;
    }
}
internal readonly struct HudAppearance
{
    internal readonly uint Epoch,Version;
    internal readonly (string Name,string Background,string Portrait,string StageName,string StageIcon,string StageCountIcon) Assets;

    internal HudAppearance(uint epoch,uint version,
        (string Name,string Background,string Portrait,string StageName,string StageIcon,string StageCountIcon) assets)
    {
        Epoch=epoch;Version=version;Assets=assets;
    }

    internal bool NewerThan(uint epoch,HudAppearance previous)=>
        Epoch==epoch && (previous.Epoch!=epoch || previous.Version==0 || Protocol.Newer(Version,previous.Version));

    internal bool Matches(uint epoch,uint version)=>Epoch==epoch && Version==version && version!=0;
    internal bool ShowBoss(float maxHp,uint epoch,uint version)=>maxHp>0 && Matches(epoch,version);
}

internal static class Protocol
{
    internal const int Version=39;
    internal const byte DefaultBossHp=10,MinBossHp=1,MaxBossHp=50;

    internal static HeroRules ReadHeroRules(NetDataReader reader)
    {
        var value=(HeroRules)reader.GetByte();
        if((value & ~(HeroRules.Challenge|HeroRules.Dlc))!=0) throw new InvalidDataException("勇者关卡设置无效");
        return value;
    }

    internal static void WritePairHello(NetDataWriter writer, string identity, HeroDlc dlc, bool dualCombat)
    {
        writer.Put(identity);
        writer.Put(dualCombat);
        writer.Put((byte)dlc);
    }

    internal static (string Identity, HeroDlc Dlc, bool DualCombat) ReadPairHello(NetDataReader reader)
    {
        var identity = ReadString(reader, 32);
        Require(reader, 2);
        byte dualCombat = reader.GetByte();
        if (dualCombat > 1) throw new InvalidDataException("勇者双端战斗标记无效");
        return (identity, ReadHeroDlc(reader), dualCombat == 1);
    }

    internal static HeroDlc ReadHeroDlc(NetDataReader reader)
    {
        if(reader.AvailableBytes!=1) throw new InvalidDataException("勇者 DLC 标记长度错误");
        var value=(HeroDlc)reader.GetByte();
        if((value & ~(HeroDlc.Koishi|HeroDlc.MokouKaguya|HeroDlc.Third))!=0) throw new InvalidDataException("勇者 DLC 标记无效");
        return value;
    }

    internal static byte ReadBossHp(NetDataReader reader)
    {
        if(reader.AvailableBytes!=1) throw new InvalidDataException("房间血量设置长度错误");
        var value=reader.GetByte();
        if(value<MinBossHp || value>MaxBossHp) throw new InvalidDataException("房间血量倍率越界");
        return value;
    }
    internal const byte ControlChannel=0, WorldChannel=1, InputChannel=2, ActionChannel=3, PairChannel=4;
    internal const byte MapleStart=5, MapleChannels=4, ChannelsCount=MapleStart+MapleChannels;

    // Keep each leaf's birth and removal in order without blocking the
    // whole pattern on one lost world packet.
    internal static byte MapleChannel(uint id)=>(byte)(MapleStart+id%MapleChannels);
    internal static byte ReliableChannel(Message type) => type switch
    {
        Message.Spawn or Message.Despawn or Message.Visual or Message.Environment or Message.EnvironmentSprite or
            Message.EffectState or Message.CampSceneNodes or Message.PlayerBeam => WorldChannel,
        Message.InputEdges or Message.InputAck => InputChannel,
        Message.Action or Message.ActionResult => ActionChannel,
        >= Message.PairHello and <= Message.PairAck => PairChannel,
        _ => ControlChannel
    };
    internal static bool LatestOnly(Message type) =>
        type is Message.Input or Message.Snapshot or Message.PlayerState or Message.HudValues or Message.HeroViewMotion or Message.HeroCombatPose
#if THOIFNET_TEST
            or Message.TestHudPositions or Message.MovementPose
#endif
        ;
    internal static bool ValidDelivery(Message type,byte channel,DeliveryMethod delivery) =>
        (byte)type is not (11 or 53 or 56)
#if !THOIFNET_TEST
        && type!=Message.TestHudPositions && type<=Message.HeroCombatSync
#endif
        && delivery switch
    {
        DeliveryMethod.ReliableOrdered => channel>=MapleStart
            ? channel<ChannelsCount && (type is Message.Spawn or Message.Despawn
#if THOIFNET_TEST
                or Message.PatternStart or Message.PatternEnd or Message.ClownpieceDerived
#endif
                )
            : !LatestOnly(type)
#if THOIFNET_TEST
                && type is not (Message.PatternStart or Message.PatternEnd or Message.ClownpieceDerived)
#endif
                && channel==ReliableChannel(type),
        DeliveryMethod.Sequenced => channel==ControlChannel && type==Message.HeroCombatPose,
        DeliveryMethod.Unreliable when type==Message.HeroCombatPose => false,
        DeliveryMethod.Unreliable => channel==0 && (LatestOnly(type) || type is Message.Environment or Message.PlayerBeam or Message.Despawn),
        _ => false
    };
    internal static bool CarriesRevision(Message type) => type is
        Message.HeroCombatInit or
        Message.BeginHero or Message.HeroScene or Message.HeroIntro or Message.CampState or Message.CampAction or
        Message.RewardChoice or Message.TradeAction or Message.TradeState or Message.HeroRetry or Message.HeroTerminal or
        Message.EndHero or Message.Prepare or Message.HeroReturned or Message.HeroTeaching or Message.HeroEncounterTip or
        Message.RestartRequest or Message.HeroViewDelta or Message.CompassInvite or Message.CompassAnswer or Message.HeroToBoss;
    internal static int ReadRequiredRevision(NetDataReader r)
    {
        Require(r,4);var revision=r.GetInt();
        if(revision<0) throw new InvalidDataException("无效的配对档依赖版本");
        return revision;
    }
    internal static bool WaitForRevision(Message type,int required,int durable,bool earlierWaiting) =>
        CarriesRevision(type) && (required>durable || earlierWaiting);

    internal const int PairWindow=8, PairPacketsPerFrame=4, PairRecordLimit=1024*1024, PairBatchSize=32;
    internal static int PairFrameBudget(int inFlight,int queued,int mtu) =>
        Math.Max(0,Math.Min(PairPacketsPerFrame,PairWindow-inFlight-queued))*mtu;
    internal static bool ReadPairChunk(NetDataReader r,int received)
    {
        int length=r.AvailableBytes-1;
        if(length<=0 || length>MaxDatagram-2 || length>PairRecordLimit-received)
            throw new InvalidDataException("配对档分块长度错误");
        var last=r.GetByte();
        if(last>1 || last==1 && received+length<66 || last==0 && received+length==PairRecordLimit)
            throw new InvalidDataException("配对档分块标记错误");
        return last==1;
    }
    internal static int RegularSnapshotBudget(int priorityBytes,int unsentReliable,int mtu,bool reduced=false) =>
        Math.Max(0,Math.Min((reduced || unsentReliable>=PairWindow?2:8)*mtu,12*mtu-priorityBytes));
    internal const int HeroMotionHeaderSize=17, HeroNodeMotionSize=27;

    internal static void WriteHeroMotion(NetDataWriter w,HeroViewMotion motion)
    {
        w.Put(motion.ParticleRate);w.Put(motion.DefeatAlpha);w.Put(motion.SceneAlpha);w.Put(motion.SelectionAlpha);
        w.Put(motion.TutorialScale);w.Put(motion.TutorialBackground);w.Put(motion.TutorialAlpha);w.Put(motion.DialogueAlpha);
    }
    internal static HeroViewMotion ReadHeroMotion(NetDataReader r)
    {
        Require(r,HeroMotionHeaderSize);
        float rate=Float(r);byte defeat=r.GetByte(),scene=r.GetByte(),selection=r.GetByte();
        float scale=Float(r),background=Float(r);byte tutorial=r.GetByte(),dialogue=r.GetByte();
        if(rate<0 || rate>100 || r.AvailableBytes%HeroNodeMotionSize!=0)
            throw new InvalidDataException("无效的勇者演出连续状态");
        return new HeroViewMotion(rate,defeat,scene,selection,scale,background,tutorial,dialogue);
    }
    internal static void WriteHeroNodeMotion(NetDataWriter w,ushort index,float x,float y,float scaleX,float scaleY,
        float angle,byte alpha,uint color)
    {
        w.Put(index);w.Put(x);w.Put(y);w.Put(scaleX);w.Put(scaleY);w.Put(angle);w.Put(alpha);w.Put(color);
    }

    internal static (ushort Index,float X,float Y,float ScaleX,float ScaleY,float Angle,byte Alpha,uint Color) ReadHeroNodeMotion(NetDataReader r)
    {
        Require(r,HeroNodeMotionSize);
        return (r.GetUShort(),Float(r),Float(r),Float(r),Float(r),Float(r),r.GetByte(),r.GetUInt());
    }

    internal static bool AcceptHeroNodeMotion(uint layout,uint appliedLayout,uint sequence,uint? previousSequence)=>
        appliedLayout!=0 && layout==appliedLayout && (previousSequence is not uint previous || Newer(sequence,previous));

    internal static uint NextViewRevision(uint revision)=>revision==uint.MaxValue?1:revision+1;

    internal static (uint Revision,uint Predecessor) ReadViewRevision(NetDataReader r)
    {
        Require(r,8);
        uint revision=r.GetUInt(),predecessor=r.GetUInt();
        if(revision==0 || predecessor!=0 && revision!=NextViewRevision(predecessor))
            throw new InvalidDataException("无效的勇者演出布局版本");
        return (revision,predecessor);
    }

    internal static bool AcceptViewRevision(uint current,uint revision,uint predecessor)=>
        (current==0 || Newer(revision,current)) && (predecessor==0 || predecessor==current);

    internal static void WriteHudAppearance(NetDataWriter w,HudAppearance appearance)
    {
        w.Put(appearance.Epoch);w.Put(appearance.Version);
        var assets=appearance.Assets;
        w.Put(assets.Name);w.Put(assets.Background);w.Put(assets.Portrait);w.Put(assets.StageName);
        w.Put(assets.StageIcon);w.Put(assets.StageCountIcon);
    }

    internal static HudAppearance ReadHudAppearance(NetDataReader r)
    {
        Require(r,8);
        uint epoch=r.GetUInt(),version=r.GetUInt();
        if(version==0) throw new InvalidDataException("HUD 外观版本无效");
        return new HudAppearance(epoch,version,(ReadString(r,128),ReadString(r,128),ReadString(r,128),
            ReadString(r,128),ReadString(r,128),ReadString(r,128)));
    }

    internal static (uint Epoch,uint Tick,uint Appearance,byte Phase) ReadHudValuesHeader(NetDataReader r)
    {
        Require(r,13);
        uint epoch=r.GetUInt(),tick=r.GetUInt(),appearance=r.GetUInt();
        byte phase=r.GetByte();
        if(phase>5 || appearance==0) throw new InvalidDataException("HUD 数值头无效");
        return (epoch,tick,appearance,phase);
    }

    internal static string Key(int version,string game,string mod) => $"THOIFNet/{version}/{game}/{mod}";
    internal const int MaxDatagram=1100;
    internal const int InputSize=26;
    internal const int InputEdgeSize=36, RedundantEdges=8;
    internal const ushort ActionMask=16|32|64|128|256;
    internal const int InputClockAndHoldsSize=4+1+5*4;
    internal static void WriteLatestInput(NetDataWriter w,uint epoch,InputSample sample,float sampled,byte delayGrowthMs,uint[] transitions)
    {
        w.Put((byte)Message.Input);w.Put(epoch);w.Put((byte)1);
        WriteInput(w,sample);
        // Guest clock, downlink feedback and the last transition per button.
        w.Put(sampled);w.Put(delayGrowthMs);
        foreach(var transition in transitions) w.Put(transition);
    }
    internal static int ReadInputCount(NetDataReader r)
    {
        Require(r,1);var count=r.GetByte();
        if(count==0 || count>3 || r.AvailableBytes<=count*InputSize+InputClockAndHoldsSize)
            throw new InvalidDataException("输入包长度无效");
        return count;
    }
    // Only the reliable stream can advance past a gap in the redundant copies.
    internal static bool ShouldApplyEdge(uint edge,uint previous,bool redundant) =>
        Newer(edge,previous) && (!redundant || edge==unchecked(previous+1));
    internal static int ReadEdgeCount(NetDataReader r,int limit,bool allowEmpty)
    {
        Require(r,1);var count=r.GetByte();
        if((count==0 && !allowEmpty) || count>limit || r.AvailableBytes!=count*InputEdgeSize)
            throw new InvalidDataException("Invalid input edge batch");
        return count;
    }
    internal static void WriteEdge(NetDataWriter w,uint id,ushort changed,InputSample sample,float time)
    {
        // Seconds on the guest's monotonic clock at input capture, including retransmissions.
        w.Put(id);w.Put(changed);WriteInput(w,sample);w.Put(time);
    }
    internal static (uint Id,ushort Changed,InputSample Sample,float SampleTime) ReadEdge(NetDataReader r)
    {
        Require(r,InputEdgeSize);
        var edge=r.GetUInt();var changed=r.GetUShort();var sample=ReadInput(r);var time=Float(r);
        if(changed==0 || (changed&~ActionMask)!=0 || (changed&(changed-1))!=0)
            throw new InvalidDataException("Invalid input edge");
        return (edge,changed,sample,time);
    }
    // Entity ids identify one birth within an epoch. Spawn is revision zero.
    internal static void WriteVisual(NetDataWriter w,uint epoch,uint id,ushort node,uint revision,float time,string sprite)
    {
        w.Put(epoch);w.Put(id);w.Put(node);w.Put(revision);w.Put(time);w.Put(sprite);
    }
    internal static (uint Epoch,uint Id,ushort Node,uint Revision,float Time,string Sprite) ReadVisual(NetDataReader r)
    {
        Require(r,18);
        var epoch=r.GetUInt();var id=r.GetUInt();var node=r.GetUShort();var revision=r.GetUInt();var time=Float(r);
        return (epoch,id,node,revision,time,ReadString(r,128));
    }
    internal static void WriteActionResult(NetDataWriter w,ActionResult result)
    {
        w.Put(result.Edge);w.Put(result.Button);w.Put((byte)result.Status);w.Put((byte)result.Mode);
        w.Put(result.StartedAt);w.Put(result.Version);
    }
    internal static void WriteInputAck(NetDataWriter w,uint epoch,uint edge,uint sequence)
    {
        w.Put(epoch);w.Put(edge);w.Put(sequence);
    }
    internal static (uint Epoch,uint Edge,uint Sequence) ReadInputAck(NetDataReader r)
    {
        if(r.AvailableBytes!=12) throw new InvalidDataException("Invalid input acknowledgement length");
        return (r.GetUInt(),r.GetUInt(),r.GetUInt());
    }
    internal static ActionResult ReadActionResult(NetDataReader r)
    {
        Require(r,16);
        uint edge=r.GetUInt();ushort button=r.GetUShort();var status=(ActionStatus)r.GetByte();
        var mode=(ActionMode)r.GetByte();var started=Float(r);var version=r.GetUInt();
        if(button==0 || (button&~ActionMask)!=0 || (button&(button-1))!=0 ||
            status<ActionStatus.Accepted || status>ActionStatus.Completed || mode>ActionMode.DefaultShoot ||
            mode==ActionMode.None && started!=0 || mode!=ActionMode.None && started<0 ||
            mode!=ActionMode.None && button!=ActionResult.ButtonFor(mode) ||
            (status==ActionStatus.Accepted && (mode==ActionMode.None || version!=1)) ||
            (status==ActionStatus.Completed && (!ActionResult.Sustained(mode) || version!=2)) ||
            (status==ActionStatus.Cancelled && mode!=ActionMode.None && !ActionResult.Sustained(mode)) ||
            (status==ActionStatus.Cancelled && version!=(mode==ActionMode.None?1u:2u)) ||
            (status is ActionStatus.Rejected or ActionStatus.Expired && (mode!=ActionMode.None || version!=1)))
            throw new InvalidDataException("Invalid native action result");
        return new ActionResult(edge,button,status,mode,started,version);
    }
    // P2's former Walking bool: bit 0 retains its meaning, bits 1–2 describe the fire startup slice.
    internal const byte WalkingFlag=1,DefaultFireFlag=2,FireEligibleFlag=4;
    internal static byte ReadPlayerCapabilities(NetDataReader r)
    {
        byte flags=r.GetByte();
        if(flags>7 || (flags&(DefaultFireFlag|FireEligibleFlag))==FireEligibleFlag)
            throw new InvalidDataException("Invalid player capabilities");
        return flags;
    }
    internal static float NextTick(float scheduled,float now,float interval) =>
        scheduled==0 ? now+interval : scheduled+(1+(float)Math.Floor((now-scheduled)/interval))*interval;
    internal static void WriteBossResult(NetDataWriter writer, uint epoch, BossOutcome outcome)
    {
        writer.Put(epoch);
        writer.Put((byte)outcome);
    }

    internal static bool ReadBossResult(NetDataReader reader, uint currentEpoch, out BossOutcome outcome)
    {
        if (reader.AvailableBytes != 5) throw new InvalidDataException("Invalid Boss result length");
        uint epoch = reader.GetUInt();
        outcome = (BossOutcome)reader.GetByte();
        if (outcome > BossOutcome.ObjectiveFailed) throw new InvalidDataException("Invalid Boss result");
        return epoch == currentEpoch;
    }

    internal static void WritePause(NetDataWriter w,uint epoch,bool paused,bool rejected=false)
    {
        w.Put(epoch);w.Put((byte)((paused?1:0)|(rejected?2:0)));
    }
    internal static (uint Epoch,bool Paused,bool Rejected) ReadPause(NetDataReader r,bool request)
    {
        if(r.AvailableBytes!=5) throw new InvalidDataException("Invalid pause packet length");
        var epoch=r.GetUInt();var flags=r.GetByte();
        if(flags>(request?1:3)) throw new InvalidDataException("Invalid pause flags");
        return (epoch,(flags&1)!=0,(flags&2)!=0);
    }
    internal const int EnvironmentSpriteHeaderSize=14;
    internal const int EnvironmentSpriteBatchLimit=128;
    internal static (int Target,int Tip) ReadCampTarget(NetDataReader r)
    {
        Require(r,8);
        int target=r.GetInt(), tip=r.GetInt();
        if(target < -1 || tip < -1 || target==-1 && tip!=-1)
            throw new InvalidDataException("营地交互提示无效");
        return (target,tip);
    }

    internal static int EnvironmentSpriteSize(string name)=>4+Encoding.UTF8.GetByteCount(name);
    internal static void WriteEnvironmentSprites(NetDataWriter w,uint epoch,uint serial,float time,
        (ushort Index,string Name)[] entries,int count)
    {
        w.Put(epoch);w.Put(serial);w.Put(time);w.Put((ushort)count);
        for(var i=0;i<count;i++) {w.Put(entries[i].Index);w.Put(entries[i].Name);}
    }
    internal static (uint Epoch,uint Serial,float Time,int Count) ReadEnvironmentSprites(NetDataReader r,
        (ushort Index,string Name)[] entries)
    {
        Require(r,EnvironmentSpriteHeaderSize);
        if (r.AvailableBytes>=MaxDatagram) throw new InvalidDataException("Environment sprite packet exceeds MTU");
        var epoch=r.GetUInt();var serial=r.GetUInt();var time=Float(r);var count=r.GetUShort();
        if(count==0 || count>EnvironmentSpriteBatchLimit) throw new InvalidDataException("Invalid environment sprite count");
        var previous=-1;
        for(var i=0;i<count;i++)
        {
            Require(r,2);var index=r.GetUShort();
            if(index<=previous) throw new InvalidDataException("Environment sprite indices are not increasing");
            entries[i]=(index,ReadString(r,128));previous=index;
        }
        if(r.AvailableBytes!=0) throw new InvalidDataException("Extra environment sprite data");
        return (epoch,serial,time,count);
    }
    // Camera and shake (7 floats), focus flag, conveyor, two player anchors.
    internal const int SnapshotHeaderSize=17, SnapshotCameraSize=14*sizeof(float)+1;
    internal static void WriteBattleFocus(NetDataWriter w, in BattleFocus focus)
    {
        w.Put(focus.Active);
        if (!focus.Active) return;
        w.Put(focus.BossX); w.Put(focus.BossY); w.Put(focus.MaxSize);
        w.Put(focus.Left); w.Put(focus.Right); w.Put(focus.Bottom); w.Put(focus.Top);
        w.Put(focus.MinX); w.Put(focus.MaxX); w.Put(focus.MinY); w.Put(focus.MaxY);
    }

    internal static BattleFocus ReadBattleFocus(NetDataReader r)
    {
        Require(r,1);
        var flag=r.GetByte();
        if (flag==0) return default;
        if (flag!=1) throw new InvalidDataException("Invalid battle camera flag");
        Require(r,11*sizeof(float));
        var focus=new BattleFocus {
            BossX=Float(r), BossY=Float(r), MaxSize=Float(r),
            Left=Float(r), Right=Float(r), Bottom=Float(r), Top=Float(r),
            MinX=Float(r), MaxX=Float(r), MinY=Float(r), MaxY=Float(r)
        };
        if (!focus.Active || focus.Left>focus.Right || focus.Bottom>focus.Top ||
            focus.MinX>focus.MaxX || focus.MinY>focus.MaxY)
            throw new InvalidDataException("Invalid battle camera bounds");
        return focus;
    }

    internal static void WriteSnapshotHeader(NetDataWriter w,uint epoch,uint tick,uint sequence,float time,bool critical,bool hasHeader)
    {
        w.Put(epoch);w.Put(tick);w.Put(sequence);w.Put(time);w.Put((byte)((critical?1:0)|(hasHeader?2:0)));
    }
    internal static (uint Epoch,uint Tick,uint Sequence,float Time,bool Critical,bool HasHeader) ReadSnapshotHeader(NetDataReader r)
    {
        Require(r,SnapshotHeaderSize);
        var epoch=r.GetUInt();var tick=r.GetUInt();var sequence=r.GetUInt();var time=Float(r);var flags=r.GetByte();
        if(flags==2 || flags>3) throw new InvalidDataException("Invalid snapshot header flags");
        if(flags==3) Require(r,SnapshotCameraSize);
        return (epoch,tick,sequence,time,(flags&1)!=0,(flags&2)!=0);
    }

    internal static readonly SnapshotPose DefaultPose=new() {Qw=1,ScaleX=1,ScaleY=1,ScaleZ=1,Color=uint.MaxValue};
    internal static void WriteSpawnNode(NetDataWriter w,SnapshotPose pose,string sprite)
    {
        WritePose(w,pose,DefaultPose,spawn:true);
        w.Put(sprite.Length!=0);
        if(sprite.Length!=0) w.Put(sprite);
    }
    internal static (SnapshotPose Pose,string Sprite) ReadSpawnNode(NetDataReader r)
    {
        var pose=ReadPose(r,DefaultPose);
        Require(r,1);var sprite=r.GetByte();
        if(sprite>1) throw new InvalidDataException("Invalid spawn sprite flag");
        return (pose,sprite==1?ReadString(r,128):"");
    }

    internal static void WriteBeam(NetDataWriter w,BeamState state)
    {
        var pose=state.Pose;
        int rotation=pose.Qx==0 && pose.Qy==0 && pose.Qz==0 && Math.Abs(pose.Qw)==1 ? 0 : Planar(pose)?1:2;
        var flags=state.Phase|((pose.Flags&16)!=0?32:0)|(pose.Z!=0?64:0)|(rotation<<7)|
            (pose.ScaleX!=1?512:0)|(pose.ScaleY!=1?1024:0)|(pose.ScaleZ!=1?2048:0)|
            ((state.Phase&4)!=0 && state.HitZ!=0?4096:0);
        w.Put((ushort)flags);w.Put(pose.X);w.Put(pose.Y);
        if((flags&64)!=0) w.Put(pose.Z);
        if(rotation!=0) WriteRotation(w,pose,rotation==1);
        if((flags&512)!=0) w.Put(pose.ScaleX);
        if((flags&1024)!=0) w.Put(pose.ScaleY);
        if((flags&2048)!=0) w.Put(pose.ScaleZ);
        if((flags&4)!=0) {w.Put(state.HitX);w.Put(state.HitY);if((flags&4096)!=0) w.Put(state.HitZ);}
    }
    internal static BeamState ReadBeam(NetDataReader r)
    {
        Require(r,10);var flags=r.GetUShort();var rotation=(flags>>7)&3;
        if(flags>8191 || rotation==3 || (flags&4096)!=0 && (flags&4)==0)
            throw new InvalidDataException("Invalid player beam flags");
        var pose=DefaultPose;pose.Flags=(byte)((flags&32)!=0?16:0);pose.X=Float(r);pose.Y=Float(r);
        if((flags&64)!=0) pose.Z=Float(r);
        if(rotation!=0) ReadRotation(r,ref pose,rotation==1);
        if((flags&512)!=0) pose.ScaleX=Float(r);
        if((flags&1024)!=0) pose.ScaleY=Float(r);
        if((flags&2048)!=0) pose.ScaleZ=Float(r);
        ValidatePose(pose);
        var state=new BeamState {Pose=pose,Phase=(byte)(flags&31)};
        if((flags&4)!=0) {state.HitX=Float(r);state.HitY=Float(r);if((flags&4096)!=0) state.HitZ=Float(r);}
        return state;
    }
    internal static bool Newer(uint next, uint previous) => unchecked((int)(next-previous))>0;
    internal static short Axis(float value)
    {
        if (float.IsNaN(value) || float.IsInfinity(value)) throw new ArgumentOutOfRangeException(nameof(value));
        return (short)Math.Round(Math.Max(-1,Math.Min(1,value))*32767);
    }
    internal static void Require(NetDataReader reader, int bytes)
    {
        if(reader.AvailableBytes<bytes) throw new InvalidDataException("数据包被截断");
    }
    // Groups start with a node count (1..512), or a high bit and a 15-bit maple ID.
    // The short form carries absolute X/Y and a planar turn. No preceding packet is needed.
    internal static (uint Id,int Count,bool Maple) ReadSnapshotGroup(NetDataReader r)
    {
        Require(r,2);
        int tag=r.GetUShort();
        if(tag>32768) return ((uint)(tag&32767),1,true);
        if(tag==0 || tag>512) throw new InvalidDataException("Invalid snapshot group count");
        Require(r,4);
        return (r.GetUInt(),tag,false);
    }
    // Only an independently aimed factory turret carries an extra rotation.
    // Like planar transforms, each angle is absolute and spans one turn.
    internal const int SparseNode=1<<15, PackedXY=1<<14, TurretNode=1<<13, NodeIndexMask=TurretNode-1;
    internal static void WriteNodeHeader(NetDataWriter writer, int index, bool sparse, bool packedXY, float? turretAngle)
    {
        int flags = index | (sparse ? SparseNode : 0) | (packedXY ? PackedXY : 0);
        if (turretAngle is float angle)
        {
            writer.Put((ushort)(flags | TurretNode));
            writer.Put(unchecked((short)Math.Round(angle % 360 * (65536.0 / 360))));
        }
        else writer.Put((ushort)flags);
    }
    internal static (int Index, bool Sparse, bool PackedXY, float? TurretAngle) ReadNodeHeader(NetDataReader reader)
    {
        Require(reader, 2);
        int flags = reader.GetUShort();
        int index = flags & NodeIndexMask;
        if (index >= 512) throw new InvalidDataException("Renderer index out of range");
        float? angle = null;
        if ((flags & TurretNode) != 0)
        {
            Require(reader, 2);
            angle = reader.GetShort() * (360f / 65536);
        }
        return (index, (flags & SparseNode) != 0, (flags & PackedXY) != 0, angle);
    }
    private const int PositionUnits=1024;
    internal static bool FitsPackedXY(in SnapshotPose p)=>
        Math.Abs(p.X*PositionUnits)<=short.MaxValue && Math.Abs(p.Y*PositionUnits)<=short.MaxValue;
    private static void WritePackedXY(NetDataWriter w,in SnapshotPose p)
    {
        w.Put((short)Math.Round(p.X*PositionUnits));
        w.Put((short)Math.Round(p.Y*PositionUnits));
    }
    private static void ReadPackedXY(NetDataReader r,ref SnapshotPose p)
    {
        p.X=(float)r.GetShort()/PositionUnits;
        p.Y=(float)r.GetShort()/PositionUnits;
    }
    internal static bool TryWriteMaple(NetDataWriter w,uint id,SnapshotPose p,SnapshotPose basis)
    {
        if(id>32767 || !Planar(p) || Math.Abs(p.Z-basis.Z)>.00001f || !FitsPackedXY(p)) return false;
        w.Put((ushort)(32768|id));
        WritePackedXY(w,p);
        WriteRotation(w,p,true);
        return true;
    }
    internal static SnapshotPose ReadMaple(NetDataReader r,SnapshotPose basis)
    {
        Require(r,6);
        ReadPackedXY(r,ref basis);
        ReadRotation(r,ref basis,true);
        return basis;
    }
    // Omitted components always refer to the immutable spawn baseline, never a previous packet.
    internal static void WritePose(NetDataWriter w,SnapshotPose p,SnapshotPose basis,bool spawn=false,bool packedXY=false)
    {
        ushort flags=(ushort)(p.Flags&15);
        if((p.Flags&16)!=0) flags|=512;
        // Keep the exact spawn baseline. World transforms acquire small rounding
        // errors during rotation, even for a fixed depth and scale.
        float tolerance=spawn?0:.00001f;
        if(Math.Abs(p.Z-basis.Z)>tolerance) flags|=16;
        if(p.Qx!=basis.Qx || p.Qy!=basis.Qy || p.Qz!=basis.Qz || p.Qw!=basis.Qw)
            flags|=(ushort)(Planar(p)?32|32768:32);
        if(Math.Abs(p.ScaleX-basis.ScaleX)>tolerance*Math.Abs(basis.ScaleX) ||
            Math.Abs(p.ScaleY-basis.ScaleY)>tolerance*Math.Abs(basis.ScaleY) ||
            Math.Abs(p.ScaleZ-basis.ScaleZ)>tolerance*Math.Abs(basis.ScaleZ)) flags|=64;
        if(p.Color!=basis.Color) flags|=128;
        if(p.AnimationId!=0) flags|=256;
        flags|=(ushort)(p.Particles<<10);
        w.Put(flags);
        if(packedXY) WritePackedXY(w,p);
        else {w.Put(p.X);w.Put(p.Y);}
        if((flags&16)!=0) w.Put(p.Z);
        if((flags&32)!=0) WriteRotation(w,p,(flags&32768)!=0);
        if((flags&64)!=0) {w.Put(p.ScaleX);w.Put(p.ScaleY);w.Put(p.ScaleZ);}
        if((flags&128)!=0) w.Put(p.Color);
        if((flags&256)!=0) {w.Put(p.AnimationId);w.Put(p.AnimationTime);}
    }
    internal static SnapshotPose ReadPose(NetDataReader r,SnapshotPose basis,bool packedXY=false)
    {
        Require(r,packedXY?6:10);
        var flags=r.GetUShort();var p=basis;
        p.Flags=(byte)((flags&15)|((flags&512)!=0?16:0));
        if(packedXY) ReadPackedXY(r,ref p);
        else {p.X=Float(r);p.Y=Float(r);}
        p.Particles=(byte)((flags>>10)&31);
        if((flags&16)!=0) p.Z=Float(r);
        if((flags&32)!=0) ReadRotation(r,ref p,(flags&32768)!=0);
        else if((flags&32768)!=0) throw new InvalidDataException("Planar flag without rotation");
        if((flags&64)!=0) {p.ScaleX=Float(r);p.ScaleY=Float(r);p.ScaleZ=Float(r);}
        if((flags&128)!=0) {Require(r,4);p.Color=r.GetUInt();}
        p.AnimationId=0;p.AnimationTime=0;
        if((flags&256)!=0) {Require(r,6);p.AnimationId=r.GetUShort();p.AnimationTime=Float(r);}
        ValidatePose(p);return p;
    }
    private static bool Planar(SnapshotPose p) => Math.Abs(p.Qx)<=.00001f && Math.Abs(p.Qy)<=.00001f;
    private static void WriteRotation(NetDataWriter w,SnapshotPose p,bool planar)
    {
        if(planar)
        {
            var halfAngle=Math.Atan2(p.Qw<0?-p.Qz:p.Qz,Math.Abs(p.Qw));
            w.Put(unchecked((short)Math.Round(halfAngle*(65536/Math.PI))));
        }
        else {w.Put(Axis(p.Qx));w.Put(Axis(p.Qy));w.Put(Axis(p.Qz));w.Put(Axis(p.Qw));}
    }
    private static void ReadRotation(NetDataReader r,ref SnapshotPose p,bool planar)
    {
        Require(r,planar?2:8);
        if(planar)
        {
            var halfAngle=r.GetShort()*(Math.PI/65536);
            p.Qx=p.Qy=0;p.Qz=(float)Math.Sin(halfAngle);p.Qw=(float)Math.Cos(halfAngle);
        }
        else {p.Qx=r.GetShort()/32767f;p.Qy=r.GetShort()/32767f;p.Qz=r.GetShort()/32767f;p.Qw=r.GetShort()/32767f;}
    }
    private static void ValidatePose(SnapshotPose p)
    {
        var length=p.Qx*p.Qx+p.Qy*p.Qy+p.Qz*p.Qz+p.Qw*p.Qw;
        if((p.Flags&~31)!=0 || p.Particles>31 || (p.Particles!=0 && (p.Particles&1)==0) || length<.99f || length>1.01f) throw new InvalidDataException("Invalid pose state");
    }
    internal static bool ValidFloat(float value) => float.IsFinite(value) && Math.Abs(value)<=1000000;
    internal static float Float(NetDataReader reader)
    {
        Require(reader,4);var value=reader.GetFloat();
        if(!ValidFloat(value)) throw new InvalidDataException("状态数值无效");
        return value;
    }
    internal static void WriteInput(NetDataWriter writer, InputSample input)
    {
        writer.Put(input.Sequence); writer.Put(input.Buttons);
        writer.Put(input.MoveX); writer.Put(input.MoveY); writer.Put(input.DpadX); writer.Put(input.DpadY); writer.Put(input.AimX); writer.Put(input.AimY); writer.Put(input.MouseX); writer.Put(input.MouseY);
    }
    internal static string ReadString(NetDataReader reader,int max)
    {
        Require(reader,2);
        var size=reader.PeekUShort();
        var bytes=size==0 ? 0 : size-1;
        if(bytes>max*4) throw new InvalidDataException("字符串过长");
        Require(reader,2+bytes);
        try
        {
            var text=reader.GetString(max);
            if(bytes>0 && text.Length==0) throw new InvalidDataException("字符串过长");
            return text;
        }
        catch(DecoderFallbackException ex) {throw new InvalidDataException("字符串编码无效",ex);}
    }
    internal static InputSample ReadInput(NetDataReader reader)
    {
        Require(reader,InputSize);
        var sequence=reader.GetUInt();
        var buttons=reader.GetUShort();
        if((buttons&~1023)!=0) throw new InvalidDataException("未知操作位");
        var sample=new InputSample(sequence,buttons,reader.GetShort(),reader.GetShort(),reader.GetShort(),reader.GetShort(),reader.GetShort(),reader.GetShort(),reader.GetFloat(),reader.GetFloat());
        if(float.IsNaN(sample.MouseX)||float.IsInfinity(sample.MouseX)||float.IsNaN(sample.MouseY)||float.IsInfinity(sample.MouseY)||Math.Abs(sample.MouseX)>10000||Math.Abs(sample.MouseY)>10000)
            throw new InvalidDataException("鼠标坐标无效");
        if(sample.MoveX==short.MinValue || sample.MoveY==short.MinValue || sample.DpadX==short.MinValue || sample.DpadY==short.MinValue || sample.AimX==short.MinValue || sample.AimY==short.MinValue)
            throw new InvalidDataException("摇杆值越界");
        return sample;
    }
}
