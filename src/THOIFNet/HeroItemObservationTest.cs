#if THOIFNET_TEST
using System.Collections.Generic;
using System.IO;
using Newtonsoft.Json;
using UnityEngine;

namespace THOIFNet;

internal sealed partial class HeroTrade
{
    internal bool ReviewGreeting=>greeting && greeting!.activeInHierarchy;
    internal bool ReviewMealShaking=>Room.Host ? guestIdle=="餐盘震动" :
        localOpening!=null && Time.time-focusStart>=localOpening.Delay+.18f;
    internal object ReviewInteraction
    {
        get
        {
            var cam=Camera.main;
            var actor=Room.Host?ActorContexts.Primary:HeroDualCamp.Guest;
            var pos=Room.Host?actor?.Player.transform.position??Vector3.zero:Room.World.CampViewer;
            return new { host=Room.Host, page=displayed.ToString(), busy=BusyMask, pending,
                line=localOpening?.Greeting, bubble=ReviewGreeting, text=greetingText?greetingText!.text:null,
                cue=currentCue?.Name, healSound=currentCue?.Heal,soundPlayed,effectPlayed, pos.x,pos.y,
                cameraX=cam.transform.position.x,cameraY=cam.transform.position.y,size=cam.orthographicSize,
                control=Room.Host?!Player.InTheInteraction:HeroDualCamp.Visible, roomLocked=Run.FixedView.CampCameraLocked,
                stations=Room.World.CampStationAnimations() };
        }
    }
}

internal static class HeroItemObservationTest
{
    internal static void Sample(string label)
    {
        if(!Plugin.Isolated || !Plugin.LoopbackTest) return;
        var descriptions=new List<object>();
        var panel=AwardPanel1.m_Instance;
        if(panel && panel.ItemParent && panel.gameObject.activeInHierarchy)
        {
            var cfg=BaseSingleTon<ConfigManager>.Instance;
            int language=BaseSingleTon<SaveManager>.Instance.SettingData.CurrentLanguageId.GetHashCode();
            foreach(Transform card in panel.ItemParent)
            {
                if(!card.gameObject.activeInHierarchy) continue;
                var body=card.Find("介绍")?.GetComponent<TransText>();
                if(!body) continue;
                var text=body!;
                var type=card.Find("类型")?.GetComponent<TransText>();
                var name=card.Find("名字")?.GetComponent<TransImage>();
                int han=0, missingHan=0;
                foreach(char ch in text.text)
                {
                    if(ch<'\u3400' || ch>'\u9fff') continue;
                    han++;
                    if(!text.font || !text.font.HasCharacter(ch)) missingHan++;
                }
                int fontId=NativeLobbyPage.Field<int>(text,"_fontId");
                int settingId=NativeLobbyPage.Field<int>(text,"fontSettingId");
                int baseSize=NativeLobbyPage.Field<int>(text,"_cacheFontSize");
                string? expected=null;
                int? expectedSize=null;
                if(NativeLobbyPage.Field<bool>(text,"inited") && text.isActiveAndEnabled)
                {
                    var id=cfg.cfgFontMap[fontId].fontIds[language];
                    expected=Path.GetFileNameWithoutExtension(cfg.cfgFont[id].path);
                    var settings=cfg.cfgFontSetting[settingId==0?1:settingId].textSettings;
                    if(language>=0 && language<settings.Length) expectedSize=(int)(baseSize*settings[language].fontSizeScale);
                }
                descriptions.Add(new { card=card.name, text.transId, length=text.text.Length, text.isActiveAndEnabled,
                    original=NativeLobbyPage.Field<string>(text,"fontName"), fontId, language, expected,
                    actual=text.font ? text.font.name : null, han, missingHan,
                    typeFont=type?.font?.name, nameSprite=name?.sprite?.name,
                    settingId, baseSize, expectedSize, text.fontSize,
                    style=text.fontStyle.ToString(), text.lineSpacing, bestFit=text.resizeTextForBestFit,
                    scaledSize=text.cachedTextGenerator.fontSizeUsedForBestFit });
            }
        }
        var run=CoopSession.HeroInFlow;
        Plugin.Log.LogInfo("206UI "+JsonConvert.SerializeObject(new {
            label, frame=Time.frameCount, host=CoopSession.Host, descriptions,
            stations=NetworkSession.Instance?.World.CampStationAnimations(),
            hostMeals=CoopSession.Host?run?.Personal(1).EatTimes:null,
            guestMeals=CoopSession.Host?run?.Personal(2).EatTimes:null
        }));
    }
}
#endif
