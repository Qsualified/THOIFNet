# 第三方组件

| 组件 | 版本 / 来源 | 许可证 |
|---|---|---|
| BepInEx | 5.4.23.6，官方 Windows x64 发布包 | MIT |
| HarmonyX（含兼容层） | BepInEx 包内 2.9.0 | MIT |
| Mono.Cecil（含 Rocks / Mdb / Pdb） | BepInEx 包内 0.10.4 | MIT |
| MonoMod.RuntimeDetour / Utils | BepInEx 包内 22.1.29.1 | MIT |
| Unity Doorstop | BepInEx 包内 4.6.0 | LGPL-2.1 |
| LiteNetLib | 2.1.5，从源码按 Unity 编译 | MIT |

许可证全文在 licenses/。Doorstop 4.6.0 未修改的对应源码及构建脚本在包内 third-party/UnityDoorstop-4.6.0-source.zip，可依据其许可自行构建和替换 winhttp.dll。

官方来源：[BepInEx 5.4.23.6](https://github.com/BepInEx/BepInEx/releases/tag/v5.4.23.6)、[HarmonyX 2.9.0](https://github.com/BepInEx/HarmonyX/tree/v2.9.0)、[Cecil 0.10.4](https://github.com/jbevain/cecil/tree/0.10.4)、[MonoMod](https://github.com/MonoMod/MonoMod/tree/v22.01.29.01)、[Doorstop 4.6.0](https://github.com/NeighTools/UnityDoorstop/tree/v4.6.0)、[LiteNetLib 2.1.5](https://github.com/RevenantX/LiteNetLib/tree/2.1.5)。

THOIFNet 只在本机编译时引用游戏自带的 Unity、Spine、Newtonsoft.Json 和其他 Managed 程序集，不将这些游戏程序集放入分发包。
