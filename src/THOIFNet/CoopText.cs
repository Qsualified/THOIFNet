using System;
using System.Collections.Generic;
using Rabi;

namespace THOIFNet;

internal static class CoopText
{
    private static readonly Dictionary<string,(string zh,string? en)> entries=new()
    {
        ["lobby.title"]=("联机房间",null),
        ["lobby.create"]=("创建房间",null),
        ["lobby.join"]=("加入房间",null),
        ["lobby.address"]=("房主地址",null),
        ["lobby.localPort"]=("监听端口",null),
        ["lobby.remotePort"]=("端口",null),
        ["lobby.recent"]=("最近连接",null),
        ["lobby.cancel"]=("取消连接",null),
        ["lobby.leave"]=("离开房间",null),
        ["lobby.leaveConfirm"]=("确定离开房间？",null),
        ["lobby.settings"]=("外观设置",null),
        ["lobby.solo"]=("单人游戏",null),
        ["lobby.soloLocked"]=("通关单人剧情并解锁勇者模式后可用",null),
        ["lobby.bossHp"]=("Boss 血量",null),
        ["lobby.challenge"]=("挑战关卡","Challenge stages"),
        ["lobby.dlc"]=("DLC关卡","DLC stages"),
        ["lobby.challengeRule"]=("勇者模式全程挑战，仅有普通版的关卡除外。","Use the challenge version of every available stage."),
        ["lobby.dlcRule"]=("双方都拥有的 DLC 关卡可按原版规则随机出现。","Include DLC stages available to both players in the draw."),
        ["lobby.hpRule"]=("双方均未准备时，房主可修改设置。血量范围为 0.1～5.0 倍。",null),
        ["lobby.less"]=("−",null),
        ["lobby.more"]=("+",null),
        ["trade.loadoutRejected"]=("配装未保存。请检查已解锁的槽位、重复装备和强度上限。",null),
        ["lobby.photo"]=("冰之勇者 · 双人合作 v{0}",null),
        ["lobby.createTitle"]=("创建联机房间",null),
        ["lobby.joinTitle"]=("加入好友房间",null),
        ["lobby.settingsTitle"]=("外观与诊断设置",null),
        ["lobby.createHintUnlock"]=("❋ 房主需先解锁勇者模式。",null),
        ["lobby.createHintAddress"]=("❋ 告知队友你的 IP／域名与监听端口。",null),
        ["lobby.createHintCapacity"]=("❋ 满员自动拒绝，可请离未准备的队友。",null),
        ["lobby.noRecent"]=("成功加入的房间将显示在这里。",null),
        ["lobby.tint"]=("P2 换色","P2 recolor"),
        ["lobby.palette"]=("P2 配色","P2 palette"),
        ["lobby.arrows"]=("P1 / P2 箭头","P1 / P2 arrows"),
        ["lobby.outline"]=("人物描边","Character outline"),
        ["lobby.diagnostics"]=("性能诊断","Performance"),
        ["lobby.listening"]=("监听端口 {0} · 等待队友加入…",null),
        ["lobby.idle"]=("尚未连接",null),
        ["lobby.diagnosticsSaved"]=("性能诊断已保存",null),
        ["lobby.kick"]=("请离",null),
        ["lobby.kickConfirm"]=("请离客机？此地址在本次房间关闭前无法重连。",null),
        ["lobby.p1"]=("P1 · 房主",null),
        ["lobby.p2"]=("P2 · 客机",null),
        ["lobby.you"]=("{0}（你）",null),
        ["lobby.waiting"]=("等待队友加入…",null),
        ["lobby.waitingPeer"]=("等待队友加入",null),
        ["lobby.ready"]=("准备",null),
        ["lobby.unready"]=("取消准备",null),
        ["lobby.readyState"]=("已准备",null),
        ["lobby.unreadyState"]=("未准备",null),
        ["lobby.readyBoth"]=("等待双方准备",null),
        ["lobby.unlocked"]=("房主需先通过单人剧情解锁勇者模式",null),
        ["lobby.pairChecking"]=("配对档 · 正在核对",null),
        ["lobby.pairReady"]=("配对档 · 已核对",null),
        ["lobby.countdown"]=("{0} 秒后进入勇者模式",null),
        ["lobby.starting"]=("正在进入勇者模式…",null),
        ["lobby.port"]=("端口 {0}",null),
        ["lobby.connectedPort"]=("连接端口 {0}",null),
        ["lobby.ping"]=("延迟  {0} ms",null),
        ["visual.tint"]=("P2 换色　{0}","P2 recolor  {0}"),
        ["visual.palette"]=("P2 配色　{0}","P2 palette  {0}"),
        ["visual.arrows"]=("P1 / P2 箭头　{0}","P1 / P2 arrows  {0}"),
        ["visual.outline"]=("人物描边　{0}","Character outline  {0}"),
        ["visual.on"]=("开启","On"),
        ["visual.off"]=("关闭","Off"),
        ["visual.sakura"]=("樱粉紫","Sakura"),
        ["visual.crimson"]=("绯红","Crimson"),
        ["visual.amber"]=("琥珀金","Amber"),
        ["visual.emerald"]=("翡翠绿","Emerald"),
        ["visual.violet"]=("紫罗兰","Violet"),
        ["lobby.savePerformance"]=("保存性能诊断",null),
        ["lobby.confirm"]=("确认",null),
        ["lobby.return"]=("返回",null),
        ["lobby.invalidPort"]=("端口必须为 1–65535",null),
        ["lobby.invalidAddress"]=("请输入房主 IP 或穿透域名，端口请单独填写",null),
        ["lobby.unavailable"]=("联机房间页加载失败，请重试。",null),
        ["lobby.restart"]=("上次离房未安全结束，请退出游戏后重新启动。",null),
        ["network.menu"]=("请在游戏主菜单创建或加入房间。",null),
        ["network.preparingHost"]=("正在准备创建房间…",null),
        ["network.preparingGuest"]=("正在解析地址并准备加入…",null),
        ["network.listening"]=("房间已创建，等待另一名玩家连接",null),
        ["network.connecting"]=("正在连接房主…",null),
        ["network.listenFailed"]=("端口监听失败，请换一个端口。",null),
        ["network.startFailed"]=("网络启动失败。",null),
        ["network.createFailed"]=("创建房间失败：{0}",null),
        ["network.joinFailed"]=("加入房间失败：{0}",null),
        ["network.cancelled"]=("已取消连接请求",null),
        ["network.guestConnected"]=("客机已连接",null),
        ["network.connected"]=("已连接房主",null),
        ["network.guestLeft"]=("客机已离开房间",null),
        ["network.left"]=("已离开房间",null),
        ["network.hostLeft"]=("房主已关闭房间",null),
        ["network.disconnected"]=("连接已断开",null),
        ["network.timeout"]=("连接超时，请检查地址、端口和网络。",null),
        ["network.version"]=("版本不一致，请核对游戏和 Mod。",null),
        ["network.full"]=("房间已满",null),
        ["network.kicked"]=("你已被房主请离，本次房间关闭前无法重连。",null),
        ["network.kickedHost"]=("已请离客机，等待另一名玩家连接",null),
        ["network.error"]=("网络错误：{0}",null),
        ["network.entrySave"]=("首次提示无法保存：{0}",null),
        ["network.recentSave"]=("最近连接无法保存：{0}",null),
        ["network.invalidLobby"]=("房间状态数据无效。",null),
        ["lobby.open"]=("请选择主菜单的「勇者模式」进入联机房间。",null),
        ["pause.coop"]=("联机设置","Co-op settings"),
        ["pause.returnCamp"]=("返回营地","Return to camp"),
        ["boss.retryPrompt"]=("{0}。重试？取消返回首营。","{0}. Retry? Cancel to return to camp."),
        ["boss.waitForHost"]=("等待房主选择重试或返回首营","Waiting for the host to retry or return to camp"),
        ["boss.waitForPeer"]=("等待队友完成结算","Waiting for your teammate"),
        ["boss.expeditionCamp"]=("Boss 远征要求尚未出发的首营配对档",null),
        ["boss.expeditionPacket"]=("Boss 远征切换消息长度错误",null),
        ["boss.expeditionAuthority"]=("只有房主可以发起 Boss 远征切换",null),
        ["boss.expeditionOrder"]=("收到 Boss 远征切换前的准备或开战消息",null),
        ["boss.return"]=("返回选关页",null),
        ["boss.win"]=("合作通关成功",null),
        ["boss.defeat"]=("全员阵亡","Team wiped out"),
        ["boss.factoryBomb"]=("机器人自爆，防守失败","Robot exploded. Defense failed"),
        ["boss.objectiveFailed"]=("战斗失败","Battle lost"),
        ["boss.teammate"]=("队友 P{0}  {1}",null),
        ["boss.spectating"]=("阵亡 · 观战",null),
        ["compass.hint"]=("地图仪",null),
        ["compass.confirm"]=("{0}邀请你进行合作boss战",null),
        ["compass.waiting"]=("等待对方确认",null),
        ["compass.withdraw"]=("撤回邀请",null),
        ["compass.declined"]=("对方拒绝了邀请",null),
        ["compass.withdrawn"]=("对方撤回了邀请",null),
        ["compass.timeout"]=("地图仪邀请已超时",null),
        ["compass.range"]=("双方需在地图仪范围内，邀请已取消",null),
        ["compass.interrupted"]=("地图仪邀请已中断",null),
        ["compass.busy"]=("当前无法发出地图仪邀请",null),
        ["debug.title"]=("THOIFNet 诊断 · v{0} · 协议 {1}",null),
        ["debug.stats"]=("FPS {0:F0}  RTT {1} ms  ↑ {2:F2} / ↓ {3:F2} Mbit/s",null),
        ["debug.playback"]=("播放缓存 {0:F0} ms · 抖动 {1:F0} ms · 快照丢包估计 {2:F1}%",null),
#if THOIFNET_TEST
        ["developer.title"]=("THOIFNet 开发验证",null),
        ["developer.dual"]=("本机双角色",null),
#endif
        ["performance.saved"]=("性能诊断已保存：{0}",null),
        ["performance.failed"]=("保存性能诊断失败：{0}",null)
    };

    private static bool english;
    internal static bool English=>english;
    internal static event Action? Changed;

    internal static void Initialize()
    {
        ReadLanguage();
        BaseSingleTon<EventManager>.Instance.RegisterEvent(EventId.OnLanguageChanged,ReadLanguage);
    }

    private static void ReadLanguage(object[]? args=null)
    {
        english=BaseSingleTon<SaveManager>.Instance.SettingData.CurrentLanguageId==LanguageId.English;
        Changed?.Invoke();
    }

    internal static string Get(string key,params object[] args)
    {
        var (zh,en)=entries[key];
        var text=english?en??zh:zh;
        return args.Length==0?text:string.Format(text,args);
    }
}
