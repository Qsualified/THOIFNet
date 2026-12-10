#if THOIFNET_TEST
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Newtonsoft.Json;
using TMPro;
using UnityEngine;
using UnityEngine.UI;

namespace THOIFNet;

internal static class Wp6PresentationTest
{
    internal static readonly bool Enabled=Environment.GetEnvironmentVariable("THOIFNET_WP6_PRESENTATION")=="1";

    internal static IEnumerator Record(NetworkSession room)
    {
        var folder=Path.Combine(Path.GetDirectoryName(Application.consoleLogPath)!,"wp6-presentation");
        Directory.CreateDirectory(folder);
        var samples=new List<object>();
        float dialogueAt=-1,tutorialAt=-1,bossAt=-1;
        int dialogueShots=0,tutorialShots=0,bossShots=0;
        var endOfFrame=new WaitForEndOfFrame();
        while(room.Connected && (dialogueShots<2 || tutorialShots<1 || bossShots<1))
        {
            yield return endOfFrame;
            if(CoopSession.HeroInFlow is not HeroRun run) continue;
            var (dialogue,tutorial)=run.FixedView.EvidenceViews(room.Host);
            bool speaking=dialogue && dialogue!.gameObject.activeInHierarchy;
            bool teaching=tutorial && tutorial!.gameObject.activeInHierarchy;
            var hud=room.World.Hud;
            bool combat=room.InBattle && !CoopSession.Starting && hud.Ready && hud.BossMax>0 &&
                BattlePanel.Instance.BossFade.gameObject.activeInHierarchy;
            float now=Time.unscaledTime;
            dialogueAt=speaking?(dialogueAt<0?now:dialogueAt):-1;
            tutorialAt=teaching?(tutorialAt<0?now:tutorialAt):-1;
            bossAt=combat?(bossAt<0?now:bossAt):-1;
            var panel=BattlePanel.Instance;
            var graphics=speaking?dialogue!.GetComponentsInChildren<Graphic>(false):Array.Empty<Graphic>();
            var bubble=run.FixedView.EvidenceBalloon(room.Host);
            if(speaking && bubble && bubble!.activeInHierarchy && !bubble.transform.IsChildOf(dialogue!.transform))
                graphics=graphics.Concat(bubble.GetComponentsInChildren<Graphic>(false)).ToArray();
            string? name=null;
            if(speaking && dialogueShots==0 && now-dialogueAt>=.55f) name="dialogue-"+ ++dialogueShots;
            else if(speaking && dialogueShots==1 && graphics.Any(g=>g.isActiveAndEnabled && g.canvasRenderer.GetInheritedAlpha()>.2f &&
                (g is TMP_Text tmp && !string.IsNullOrWhiteSpace(tmp.text) || g is Text text && !string.IsNullOrWhiteSpace(text.text))))
                name="dialogue-"+ ++dialogueShots;
            else if(teaching && tutorialShots==0 && now-tutorialAt>=.25f) {tutorialShots++;name="tutorial-1";}
            else if(combat && bossShots==0 && now-bossAt>=.65f) {bossShots++;name="boss-hud";}
            if(name==null) continue;
            samples.Add(new {Name=name,Frame=Time.frameCount,room.Epoch,DialogueAge=now-dialogueAt,TutorialAge=now-tutorialAt,
                Dialogue=graphics.Where(g=>g.enabled && g.canvasRenderer.GetInheritedAlpha()>.01f).Select(g=>new {
                    g.name,Text=g is TMP_Text tmp?tmp.text:g is Text text?text.text:null,
                    Sprite=g is Image img && img.sprite?img.sprite.name:null,
                    Texture=g is Image image && image.sprite?image.sprite.texture.name:null
                }).ToArray(),
                Tutorial=teaching?new {tutorial!.Target.transId,Root=tutorial.name.Replace("(Clone)","").Trim()}:null,
                Boss=combat?new {hud.BossName,hud.BossBackground,hud.Portrait,hud.StageName,hud.StageIcon,hud.StageCountIcon,
                    NameSprite=panel.BossName.sprite?.name,PortraitSprite=panel.BossPortrait.sprite?.name}:null});
            var image=ScreenCapture.CaptureScreenshotAsTexture();
            try {File.WriteAllBytes(Path.Combine(folder,name+".png"),image.EncodeToPNG());}
            finally {UnityEngine.Object.Destroy(image);}
            File.WriteAllText(Path.Combine(folder,"frames.json"),JsonConvert.SerializeObject(samples,Formatting.Indented));
        }
    }
}
#endif
