# 掼蛋桌面版

Windows 单机完整升级赛。你和对家 AI 搭档，对战左右两位 AI；双方从 2 开始，先过 A 的一方获胜。无需联网和素材文件，不保存牌局。

## 启动

需要 Windows 和 .NET 8 SDK。从仓库根目录运行：

```powershell
dotnet run --project game/Guandan.csproj -c Debug
```

也可在 Visual Studio 中打开 `game/Guandan.sln`。发布构建命令：

```powershell
dotnet build game/Guandan.sln -c Release
```

牌桌上点选手牌后用「出牌」提交；「提示」只帮你选牌，「过牌」只在跟牌时可用。进贡和还贡时，只有符合规则的牌可以选择。规则及验收项见 [掼蛋需求](../docs/掼蛋需求.md)。

牌桌顶部的「AI 出牌停顿」可设为 0、1、2、3、4、5 秒，默认 1 秒。AI 打出的牌从其座位飞到桌心，出完后思考动作立刻回到待机。只有下一位也是 AI 时，才在动画或过牌亮出后按设置停顿，这段停顿就是下一家的思考；过牌也会先思考再亮出。轮到玩家时，动画结束即可操作。整数设置在重启后保留，旧版本保存的小数设置会恢复为默认值。不保存牌局。

AI 智能分为基础、中级、高级三档，默认中级，三家 AI 共用同一档。可以在主菜单选择，也可以在牌桌顶部的「AI 智能」中修改；牌局中修改的档位从下一副开始生效，设置在重启后保留。
- **基础**：按最小可出的牌压牌。
- **中级**：会拆牌规划、保留炸弹，并与队友配合。
- **高级**：在中级基础上记牌，根据公开信息推演全局，按队伍胜率决策。每步最多演算约 1.5 秒，算完才亮出牌或过牌；这段演算加在出牌停顿之后。

所有档位的 AI 都只读取自己的手牌和公开信息，不会看其他座位的手牌。

运行牌型、完整对局模拟、三档 AI 合法性与时限检查，以及 WPF 视图冒烟检查（不需要第三方测试包）：

```powershell
dotnet run --project game/checks/Guandan.Checks.csproj -c Release
```

如需复式强度对比，设置 `GUANDAN_CHECK_AI_STRENGTH` 指定局数（每局正反各打一副）。`GUANDAN_CHECK_AI_MS` 可设置高级 AI 每步的思考毫秒数，默认 150：

```powershell
$env:GUANDAN_CHECK_AI_STRENGTH = "60"; dotnet run --project game/checks/Guandan.Checks.csproj -c Release
```
