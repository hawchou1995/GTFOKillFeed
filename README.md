# KillFeed 1.2.50

GTFO 客户端反馈插件：击杀卡片、头顶图标、伤害数字、命中标记与音效、焦点敌人血条、尸体视觉反馈及倒地队友标记。敌人血量优先读取可选前置 HawCore 的 Host 数据，缺失或过期时回退本地血量（DamageSync 仅作为可选兼容来源）；本插件不实现自定义网络同步，也不依赖或改动 CombatPanel。

## 从 1.2.48 升级

- 安装并启用 HawCore 时，KillFeed 的全部配置读写、总开关、音效绑定与热重载统一使用 HawCore 全局配置 `<HawCore Root>/KillFeed.cfg`；首次从当前档位旧 `HawChow.GTFOKillFeed.cfg` 原样复制，已有全局文件不覆盖。总开关改为 HawCore 的 `[模组管理] 启用模组`。未安装或未启用 HawCore 时，回退到按档位的 `BepInEx/config/HawChow.GTFOKillFeed.cfg` 与 `General/Enabled`。
- 敌人名称文件 `HawChow.KillFeed.EnemyNames.json` 在 HawCore 启用时优先读写全局目录，缺失且本档有旧文件时迁移；无 HawCore 时仍读写 `BepInEx/config/`。
- 卡片与敌人血条的文字样式首次准备分摊到多个重绘帧；血条关闭时不提前创建样式，已有焦点目标时仍在绘制前一次补齐；显示结果与字体不变，无新增配置键。
- 1.2.45 起移除对 DamageSync 的包依赖，1.2.48 修复 F9 预览卡片装备图标。完整历史见 [更新日志](CHANGELOG.md)。

完整功能与历史记录见 [包内介绍](Thunderstore/README.md) 和 [更新日志](CHANGELOG.md)。

## 安装

从 [Thunderstore GTFO 页面](https://thunderstore.io/c/gtfo/p/HawChow/KillFeed/) 或 [GitHub Releases](https://github.com/hawchou1995/GTFOKillFeed/releases) 下载。r2modman 自动安装以下前置依赖：

1. `BepInEx-BepInExPack_GTFO-3.2.3`
2. `HawChow-HawCore-1.0.0`（未安装或未启用时，KillFeed 回退到按档位配置与本地血量）

手动安装时将 ZIP 的 `BepInEx` 内容合入对应 profile，并自行安装依赖。已有 `BepInEx/config` 配置不需要删除或覆盖。

## 默认值与控制

- `Card/Enabled` 默认 `true`；`KillIcon/HeadEnabled` 默认 `false`；两者可同时开启。
- `KillIcon/Opacity` 默认 `0.5`。
- `HitSound/Enabled` 父开关默认 `true`；全新配置的 `HitSound/HitEnabled`、`KillEnabled` 默认 `false`，`HitVolume`、`KillVolume` 默认 `0.4`。
- `HitSound/Volume` 默认 `0.8`；`HitSound/MuteVanillaIndicator` 默认 `false`。旧配置迁移保留原有开关和音量，不主动覆盖既有值。
- F7 切换显示，F9 仅预览；保存配置可热重载。安装并启用 HawCore 时配置位于 `<HawCore Root>/KillFeed.cfg`，总开关为 HawCore `[模组管理] 启用模组`；否则位于 `BepInEx/config/HawChow.GTFOKillFeed.cfg`。全部配置键见 [配置清单](docs/FEATURE-SWITCHES.md)，迁移语义见 [显示开关](docs/KILLVIEW.md)。

## 源码与复现

- 生产源码位于 `src/HawChow.GTFOKillFeed/`，构建入口为 `src/GTFOKillFeed.csproj`。
- `global.json` 保持 SDK **6.0.428**、`rollForward=latestPatch`；不分发 GTFO、BepInEx 或 interop DLL。
- 按 [复现说明](docs/REPRODUCE.md) 提供自己的 `GTFO_DIR`。使用 SDK 8.0.428 与只读 Survival 档 interop 重建，DLL SHA256 为 `a91e1af274cd1738b771e355ac6ea9fb6eae48674874253de6dc6c8ee9bdc3bb`，与 1.2.50 发布包一致。
- 六组测试：刚体 48 种切换和 7 项音频回放、策略 Smoke 1,963 条、HUD API 边界重放 54 条、真实 BepInEx 配置 141 条、策略回归 424 条、组合回归 427 条；另有 `KillFeed.IlGuard` 和 9 个 PowerShell IL 检查。它们验证构建和接线，不代替 Unity 实机画面。
- `Thunderstore/` 保存实际发布 ZIP 的文档与图标原字节；根 README 是源码仓说明，不是 ZIP 中 README 的替代副本。

## 反馈

[qingju.me](https://qingju.me) · [小黑盒开黑频道](https://chat.xiaoheihe.cn/in1wpsjd)
