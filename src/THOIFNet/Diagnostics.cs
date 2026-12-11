using System.IO;
using System.Linq;
using Newtonsoft.Json;
using Spine.Unity;
using UnityEngine;
using UnityEngine.Rendering.Universal;
using UnityEngine.UI;

namespace THOIFNet;

#if THOIFNET_TEST
internal static class Diagnostics
{
    private static object PanelState()
    {
        var p=BattlePanel.Instance;
        object View(GameObject go)=>new {name=go.name,path=go.transform.parent.name,go.activeSelf,go.activeInHierarchy};
        return new {BE=View(p.BE),Fever=View(p.Fever),p.enabled,spellEnabled=p.SpellChange.enabled,Indicators=new {Parent=View(p.Parent),Up=View(p.Up.gameObject),Left=View(p.Left.gameObject),Right=View(p.Right.gameObject),UpPosition=p.Up.anchoredPosition.ToString(),LeftPosition=p.Left.anchoredPosition.ToString(),RightPosition=p.Right.anchoredPosition.ToString()},NativeHealth=new {p.PlayerHPParent.name,p.PlayerHPParent.gameObject.activeInHierarchy,Images=p.PlayerHPParent.GetComponentsInChildren<Image>(true).Select(i=>new{i.name,i.enabled,i.gameObject.activeInHierarchy,i.canvasRenderer.cull,alpha=i.color.a}).ToArray()},HealthVisible=CoopHud.HealthVisible,Health=CoopHud.HealthRoot!=null?CoopHud.HealthRoot.GetComponentsInChildren<Image>(true).Select(i=>new{i.name,i.enabled,i.gameObject.activeSelf,i.gameObject.activeInHierarchy,Sprite=i.sprite!=null?i.sprite.name:"",Override=i.overrideSprite!=null?i.overrideSprite.name:"",Color=i.color.ToString(),Alpha=i.canvasRenderer.GetAlpha(),i.canvasRenderer.cull,Size=i.rectTransform.rect.ToString(),Position=i.rectTransform.position.ToString(),Scale=i.transform.lossyScale.ToString(),Ancestors=i.GetComponentsInParent<CanvasGroup>(true).Select(g=>new{g.name,g.alpha,g.gameObject.activeInHierarchy}).ToArray()}).ToArray():null};
    }
    internal static void Capture(string filename="visual-diagnostics.json")
    {
        if(!IntegrationTest.AutomaticCapture(filename)) return;
        var cameras=Camera.allCameras.Select(c=>new {
            name=c.name,active=c.isActiveAndEnabled,position=c.transform.position.ToString(),rotation=c.transform.eulerAngles.ToString(),
            c.orthographicSize,c.orthographic,c.cullingMask,clear=c.clearFlags.ToString(),c.depth,
            renderer=c.GetComponent<UniversalAdditionalCameraData>()?.renderType.ToString()
        }).ToArray();
        var images=Object.FindObjectsByType<Image>(FindObjectsSortMode.None).Select(i=>new {
            name=i.name,parent=i.transform.parent?.name,size=i.rectTransform.rect.ToString(),color=i.color.ToString(),
            sprite=i.sprite!=null?i.sprite.name:"",i.enabled,alpha=i.canvasRenderer.GetAlpha(),i.canvasRenderer.cull,
            position=i.rectTransform.position.ToString(),hierarchy=string.Join("/",i.GetComponentsInParent<Transform>().Reverse().Select(t=>t.name)),
            spriteRect=i.sprite!=null?i.sprite.rect.ToString():"",texture=i.sprite!=null?i.sprite.texture.name:""
        }).ToArray();
        var nodes=Object.FindObjectsByType<Renderer>(FindObjectsSortMode.None).Where(r=>!(r is ParticleSystemRenderer)).Take(120).Select(r=>new {
            name=r.name,parent=r.transform.parent?.name,type=r.GetType().Name,r.enabled,active=r.gameObject.activeInHierarchy,
            position=r.transform.position.ToString(),scale=r.transform.lossyScale.ToString(),layer=r.gameObject.layer,
            viewport=Camera.main.WorldToViewportPoint(r.transform.position).ToString(),
            shader=r.sharedMaterial?.shader.name,
            vertices=r.GetComponent<MeshFilter>()?.sharedMesh?.vertexCount,
            sprite=(r as SpriteRenderer)?.sprite?.name, animation=r.GetComponent<SkeletonAnimation>()?.AnimationName
        }).ToArray();
        var rigs=Object.FindObjectsByType<SkeletonAnimation>(FindObjectsInactive.Include,FindObjectsSortMode.None).Where(r=>r.gameObject.scene.IsValid() && r.Skeleton!=null).Select(r=>new {
            r.name,r.enabled,r.timeScale,UpdateMode=r.UpdateMode.ToString(),r.gameObject.activeInHierarchy,
            Position=r.transform.position.ToString(),Scale=r.transform.lossyScale.ToString(),
            Actor=ActorContexts.Resolve(r)?.Id,CanChange=ActorContexts.Resolve(r)?.Player.GetComponent<PlayerSpine>()?.CanChange,
            Animation=r.AnimationState.GetCurrent(0)?.Animation?.Name,TrackTime=r.AnimationState.GetCurrent(0)?.TrackTime,
            TrackScale=r.AnimationState.GetCurrent(0)?.TimeScale,SkeletonColor=new {r.Skeleton.R,r.Skeleton.G,r.Skeleton.B,r.Skeleton.A},
            Mesh=r.GetComponent<MeshFilter>()?.sharedMesh?.vertexCount,
            Slots=r.Skeleton.Slots.Select(s=>new {s.Data.Name,Attachment=s.Attachment?.Name,s.A,Deform=s.Deform.Count}).ToArray(),
            DrawOrder=r.Skeleton.DrawOrder.Select(s=>s.Data.Name).ToArray(),
            Bones=r.Skeleton.Bones.Select(b=>new {b.Data.Name,b.X,b.Y,b.Rotation,b.ScaleX,b.ScaleY}).ToArray()
        }).ToArray();
        var particles=Object.FindObjectsByType<ParticleSystem>(FindObjectsInactive.Include,FindObjectsSortMode.None).Where(p=>p.gameObject.scene.IsValid()).Select(p=>new {
            p.name,Parent=p.transform.parent?.name,p.gameObject.activeInHierarchy,p.isPlaying,p.isEmitting,p.particleCount,
            Loop=p.main.loop,Size=p.main.startSize.constant,Space=p.main.simulationSpace.ToString(),Position=p.transform.position.ToString()
        }).ToArray();
        File.WriteAllText(Path.Combine(Plugin.SaveDirectory,filename),
            JsonConvert.SerializeObject(new {Time=Time.realtimeSinceStartup,cameras,images,nodes,rigs,particles,input=ActionDiagnostics.Current,BattleTime=new {UIMgr.Instance.BattleTime.text,UIMgr.Instance.BattleTime.enabled,UIMgr.Instance.BattleTime.gameObject.activeInHierarchy},networkCamera=NetworkSession.Instance?.World.CameraDiagnostics,lateCalls=Plugin.Instance.LateCalls,panel=PanelState(),music=BattleMusic.Report,scripts=Object.FindObjectsByType<MonoBehaviour>(FindObjectsSortMode.None).Where(s=>s.GetType().Assembly==typeof(Player).Assembly).Select(s=>new{name=s.name,type=s.GetType().Name,s.enabled,scene=s.gameObject.scene.name}).ToArray()},Formatting.Indented));
    }
}
#endif
