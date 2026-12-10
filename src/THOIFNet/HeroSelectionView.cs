using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using HarmonyLib;
using UnityEngine;
using UnityEngine.EventSystems;
using UnityEngine.UI;
using Object=UnityEngine.Object;

namespace THOIFNet;

// The guest displays an input-free copy of the same native prefab. Only its visual
// state is replicated: neither native ShowInterval is safe to run on a spectator.
internal static class HeroSelectionView
{
    private static readonly AccessTools.FieldRef<LevelSelected,List<RowCfgHot>> hotRows=
        AccessTools.FieldRefAccess<LevelSelected,List<RowCfgHot>>("hots");

    private static int Flags(params GameObject[] nodes)
    {
        int bits=0;
        for(int i=0;i<nodes.Length;i++) if(nodes[i].activeSelf) bits|=1<<i;
        return bits;
    }
    private static void ApplyFlags(int bits,params GameObject[] nodes)
    {
        for(int i=0;i<nodes.Length;i++) nodes[i].SetActive((bits&(1<<i))!=0);
    }
    private static GameObject[] LevelParts(LevelSelected p)=>new[]{p.已通关样式,p.未通关样式,p.BtnL.gameObject,p.BtnR.gameObject,
        p.BtnL1.gameObject,p.BtnR1.gameObject,p.AwardTip,p.AwardCoin,p.AwardItem};
    private static GameObject[] RoomParts(RoomSelected p)=>new[]{p.左侧有内容,p.左侧无内容,p.左侧无内容1,p.右侧有内容,p.右侧无内容,p.右侧无内容1,
        p.左侧遭遇提示,p.右侧遭遇提示,p.镶嵌按钮,p.镶嵌按钮.transform.GetChild(0).gameObject,p.宝石图片,
        p.左框.transform.Find("亮光").gameObject,p.右框.transform.Find("亮光").gameObject};
    private static GameObject[] HeatParts(Transform row)
    {
        var unlocked=row.Find("已解锁");
        return new[]{row.Find("锁").gameObject,unlocked.Find("Toggle").gameObject,unlocked.Find("首次物品奖励").gameObject,
            unlocked.Find("首次代币奖励").gameObject,unlocked.Find("代币奖励").gameObject};
    }

    internal static void Capture(List<int> values)
    {
        values.Clear();
        var data=CoopSession.RequireHeroFlow().Shared;
        if(data.Out.Count==0)
        {
            var page=LevelSelected.Instance;
            // Native Calc fills the label strings asynchronously. The selected rows already
            // contain the reward values and work before the text is initialized.
            int coins=0,items=0;
            values.Add(1);values.Add(data.CurLevelIndex);values.Add(Flags(LevelParts(page))&63);
            values.Add(Mathf.RoundToInt(page.ItemParent.GetComponent<RectTransform>().anchoredPosition.y));
            values.Add(Mathf.RoundToInt(page.Content.anchoredPosition.y));
            values.Add(page.CurBtn && page.CurBtn.transform.parent==page.ItemParent ? page.CurBtn.transform.GetSiblingIndex() : -1);
            values.Add(0);values.Add(0);
            if(page.已通关样式.activeSelf)
            {
                var rows=hotRows(page);
                for(int i=0;i<rows.Count;i++)
                {
                    var row=page.ItemParent.GetChild(i);
                    var parts=HeatParts(row);
                    var hot=rows[i];
                    bool selected=parts[1].GetComponent<Toggle>().isOn;
                    values.Add(hot.id);
                    values.Add(Flags(parts)|(selected?32:0));
                    if(selected && row.gameObject.activeInHierarchy)
                    {
                        bool first=!data.Hots.Contains(hot.id);
                        coins+=first?hot.firstAward2:hot.award;
                        if(first) items+=hot.firstAward1?.Count??0;
                    }
                }
            }
            if(coins!=0 || items!=0) values[2]|=64;
            if(coins!=0) values[2]|=128;
            if(items!=0) values[2]|=256;
            values[6]=coins;values[7]=items;
            return;
        }
        var rooms=RoomSelected.Instance;
        values.Add(2);values.Add(Flags(RoomParts(rooms)));values.Add(rooms.底图左图片.IndexOf(rooms.底图左.sprite));
        values.Add(rooms.底图右图片.IndexOf(rooms.底图右.sprite));values.Add(rooms.扳手图片.IndexOf(rooms.扳手.sprite));
        values.Add(Mathf.RoundToInt(Mathf.DeltaAngle(0,rooms.扳手Trans.localEulerAngles.z)));values.Add(data.HasReiSen?1:0);
        for(var column=0;column<2;column++)
        {
            var side=column==0?rooms.左侧内容父物体:rooms.右侧内容父物体;
            for(int i=1;i<=4;i++)
            {
                var line=side.GetChild(i);
                values.Add(line.gameObject.activeSelf ? line.GetComponent<TransText>().transId : -1);
            }
        }
        values.Add(rooms.最大数量);
    }

    internal static NewPanelBase Create(int kind)
    {
        var source=kind==1 ? (NewPanelBase)LevelSelected.Instance : RoomSelected.Instance;
        var panel=kind==1?PanelEnum.热度与难度界面:PanelEnum.房间选择界面;
        var copy=CoopSession.RequireHeroFlow().FixedView.CreateNativePanel(panel,source,Inert);
        copy.SetActive(true);
        return copy.GetComponent<NewPanelBase>();
    }

    internal static void Inert(GameObject copy)
    {
        // The native singleton remains inactive. Never register the copy with UIMgr or InputMgr.
        foreach(var script in copy.GetComponentsInChildren<MonoBehaviour>(true))
            if(script is EventTrigger || script.GetType().Assembly==typeof(Player).Assembly &&
                !(script is Graphic || script is KeyTip || script is InputTipTool)) script.enabled=false;
        foreach(var item in copy.GetComponentsInChildren<Selectable>(true))
        {
            item.navigation=new Navigation{mode=Navigation.Mode.None};
            if(item is Button button) button.onClick=new Button.ButtonClickedEvent();
            if(item is Toggle toggle) toggle.onValueChanged=new Toggle.ToggleEvent();
        }
        foreach(var graphic in copy.GetComponentsInChildren<Graphic>(true)) graphic.raycastTarget=false;
        var group=copy.GetComponent<CanvasGroup>();
        group.blocksRaycasts=false;
        group.interactable=false;
        group.alpha=0;
        foreach(var animator in copy.GetComponentsInChildren<Animator>(true)) animator.fireEvents=false;
    }

    internal static void Apply(NewPanelBase copy,int[] state,int[] previous)
    {
        if(copy is LevelSelected p)
        {
            int rows=(state.Length-8)/2;
            if(state.Length<8 || (state.Length-8)%2!=0 || rows>p.ItemParent.childCount ||
                (uint)state[1]>=p.Text1.Count || (uint)state[1]>=p.Text2.Count ||
                state[5]<-1 || state[5]>=p.ItemParent.childCount || state[6]<0 || state[7]<0)
                throw new InvalidDataException("无效的勇者楼层显示状态");
            ApplyFlags(state[2],LevelParts(p));
            if(previous.Length==0 || previous[1]!=state[1])
            {
                p.CurLevel.SetSpriteAsync(p.Text1[state[1]]); p.CurLevel1.SetSpriteAsync(p.Text1[state[1]]);
                p.LevelInfo.UpdateTrans(p.Text2[state[1]]); p.LevelInfo1.UpdateTrans(p.Text2[state[1]]);
            }
            p.Content.anchoredPosition=new Vector2(0,state[4]);
            p.ItemParent.GetComponent<RectTransform>().anchoredPosition=new Vector2(0,state[3]);
            p.CoinCount.text=state[6].ToString(); p.ItemCount.text=state[7]+"x";
            for(int i=0;i<p.ItemParent.childCount;i++)
            {
                var row=p.ItemParent.GetChild(i);
                bool shown=i<rows;
                row.gameObject.SetActive(shown);
                if(!shown) continue;
                if(previous.Length>9+2*i && previous[8+2*i]==state[8+2*i] && previous[9+2*i]==state[9+2*i] &&
                    (previous[5]==i)==(state[5]==i)) continue;
                var hot=BaseSingleTon<ConfigManager>.Instance.cfgHot[state[8+2*i]];
                int flags=state[9+2*i];
                var parts=HeatParts(row); ApplyFlags(flags,parts);
                bool locked=parts[0].activeSelf;
                row.GetComponent<ButtonBase>().CurType=locked?0:1;
                row.Find("名字").GetComponent<TransImage>().SetSpriteAsync(locked?"热度未解锁名字":hot.name);
                var info=row.Find("效果").GetComponent<TransText>();
                info.UpdateTrans(locked?hot.lockInfo:hot.info);
                info.color=locked?p.未解锁字色:p.已解锁字色;
                parts[1].GetComponent<Toggle>().SetIsOnWithoutNotify((flags&32)!=0);
                parts[3].transform.Find("数量").GetComponent<Text>().text=hot.firstAward2.ToString();
                parts[4].transform.Find("数量").GetComponent<Text>().text=hot.award.ToString();
                var button=row.GetComponent<ButtonBase>();
                if(button.TypeImage1) button.TypeImage1.SetSpriteAsync(i==state[5]?button.SelectedSprites1[button.CurType]:button.Normals1[button.CurType]);
            }
            return;
        }
        var room=(RoomSelected)copy;
        if(state.Length!=16 || (uint)state[2]>=room.底图左图片.Count || (uint)state[3]>=room.底图右图片.Count ||
            (uint)state[4]>=room.扳手图片.Count) throw new InvalidDataException("无效的勇者选房显示状态");
        // Tool014 normally reads the playing singleton. Use its original spacing and scale
        // tables on this copy, with the item count from the host's draw.
        room.最大数量=state[15];
        foreach(var layout in room.GetComponentsInChildren<Tool014>(true))
        {
            if((uint)state[15]>=layout.各数量对应间隔.Count || (uint)state[15]>=layout.各数量对应缩放.Count)
                throw new InvalidDataException("无效的勇者房间排版索引");
            layout.GetComponent<VerticalLayoutGroup>().spacing=layout.各数量对应间隔[state[15]];
            layout.transform.localScale=Vector3.one*layout.各数量对应缩放[state[15]];
        }
        ApplyFlags(state[1],RoomParts(room));
        room.底图左.sprite=room.底图左图片[state[2]]; room.底图右.sprite=room.底图右图片[state[3]];
        room.扳手.sprite=room.扳手图片[state[4]];
        room.扳手Trans.localRotation=Quaternion.Euler(0,0,state[5]);
        string pose=state[6]!=0?"初始已镶嵌":"初始未镶嵌";
        var animator=room.GetComponent<Animator>();
        if(!animator.GetCurrentAnimatorStateInfo(0).IsName(pose)) animator.Play(pose);
        int index=7;
        foreach(var side in new[]{room.左侧内容父物体,room.右侧内容父物体})
            for(int i=1;i<=4;i++)
            {
                var line=side.GetChild(i); int id=state[index++];
                line.gameObject.SetActive(id>=0);
                if(id>=0) line.GetComponent<TransText>().UpdateTrans(id);
            }
    }
}
