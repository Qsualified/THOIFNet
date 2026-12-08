using System;
using System.Linq;
using UnityEngine;

namespace THOIFNet;

internal static class DeveloperOverlayTest
{
    internal static readonly bool Manual=Environment.GetCommandLineArgs().Contains("--thoifnet-developer");
    private static bool visible;

    internal static void Toggle()
    {
        if(Input.GetKeyDown(KeyCode.F10)) visible=!visible;
    }

    internal static void Draw()
    {
        var plugin=Plugin.Instance;
        if(!visible || !plugin.LobbyAvailable || CoopLobbyPage.NativeModalOpen) return;
        var room=plugin.Room;
        var mainMenu=MainMenuPanel.Instance?.gameObject.activeInHierarchy==true;
        bool dual=Plugin.Isolated && mainMenu && room==null && !plugin.Connecting;
        if(!dual) return;

        GUILayout.BeginArea(new Rect(20,145,255,93),GUI.skin.box);
        GUILayout.Label(CoopText.Get("developer.title"));
        if(GUILayout.Button(CoopText.Get("developer.dual")))
        {
            visible=false;
            CoopSession.BeginLocal();
        }
        GUILayout.EndArea();
    }
}
