# RimTalkWatcher · 旁观叙事者

给你的殖民地添一位「旁观叙事者」——她静静看着你的一切，在值得开口的时刻说上一句。

她不干预游戏，只是看着：袭击打响时实时解说战况，寒冬来临感叹一句，小人濒临崩溃时替他说话。支持电影字幕式显示（5 种显示方式）、免费语音朗读（可接自定义云端语音/克隆音色）、桌宠，你也可以以「玩家」身份加入对话。内置默认叙事者「大肥鱼」，开档即用，名字和人格都能改。

- **创意工坊**：https://steamcommunity.com/sharedfiles/filedetails/?id=3840762831
- **适用版本**：RimWorld 1.7
- **界面语言**：简体中文 / English

## 依赖（前置）

- [Harmony](https://steamcommunity.com/sharedfiles/filedetails/?id=2009463077)
- [Interaction Bubbles](https://steamcommunity.com/sharedfiles/filedetails/?id=1516158345)
- [RimTalk](https://steamcommunity.com/sharedfiles/filedetails/?id=3551203752)（需在 RimTalk 中配好 AI 服务，本模组的发言走它的连接）

## 仓库结构

| 目录/文件 | 说明 |
|---|---|
| `Source/` | C# 源码（纯 Harmony） |
| `1.7/` | 1.7 版编译产物 Assemblies |
| `1.6/` | 1.6 旧版 DLL |
| `Data/` `Defs/` `Languages/` `Textures/` | 玩家侧数据与本地化 |
| `LoadFolders.xml` | 多版本加载清单 |
| `compile.ps1` / `deploy.ps1` | 编译与部署脚本 |

## 许可证

本项目以 [CC BY-NC 4.0](https://creativecommons.org/licenses/by-nc/4.0/)（署名-非商业性使用）授权发布。允许自由分享与改编（需署名、注明许可），**不得用于商业目的**。
