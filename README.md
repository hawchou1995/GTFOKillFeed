# KillFeed 1.2.63

## 用途

KillFeed 在 GTFO 中显示本机命中反馈、伤害数字、敌人血条、击杀卡片和本局得分。模组依赖 `BepInEx-BepInExPack_GTFO-3.2.4` 与 `HawChow-HawCore-1.3.28`，用模组包管理器安装即可自动带上依赖。手动安装时把包内文件放入 `BepInEx/plugins`，并自行安装这两项前置。

[青橘社区反馈](https://qingju.me) 与 [小黑盒开黑频道](https://chat.xiaoheihe.cn/in1wpsjd)

## 功能详情

### 击杀归属、计数与得分

主机和接收方都使用支持击杀归属的新版 HawCore 并完成握手时，KillFeed 与战斗面板共用同一份权威击杀结果。即使本机没有抓到致命一击，只要是自己的击杀也会记一次。同一只怪只计一次，不会重复加分或重复弹卡片，房主判定属于队友时本机的估算会自动改正。旧版主机或缺少新版核心时保持原有统计与本地估算，不需要房主额外更换模组。

主机装有支持共享累计积分的新版 HawCore 时，血条下方的击杀计数与总分直接采用核心确认的累计结果：主机判定属于队友或数值下降时按核心结果就地修正，不再把本地估算重复加上去；核心缺失、旧版或断开时继续显示本地累计与估算。

本机玩家血条下方按 Minor / Elite / Boss 分档累计本机击杀，离开远征后清零。精确计数与击杀卡片、头顶图标共用同一次击杀判定。无法确认 HUD 锚点时暂不绘制，计数不受影响。

客机在同一条生命、同一伤害组件和同一正血量基准下，按相邻有效本机命中最多间隔 750 ms 累计，而不是自首击起的固定窗口。累计达到致死值后，仍须在 750 ms 内收到同一目标的死亡确认，该期限不随命中续期。过量伤害或队友击杀不会记给自己，已知其他来源击杀时放弃估算。含估算的档位标 `~`，可能漏计或误归属，后到的精确结果会原位替换。开启卡片时，估算成功会显示带 `~` 的卡片，不播放击杀音效或生成头顶图标。精确结果晚到会原位修正，保留出现时间。

卡片下方合并显示最近的命中分、击杀分和小计。本机血条下的击杀统计最左侧显示本局总分 PT。命中按有效伤害 1 点计 1 分，小数累计，不计超出剩余血量的部分。客机未同步时使用本机预测值，可能与主机不同。连击窗口由核心提供，至少 3 秒：装有支持共享计时的新版 HawCore 时，取 3 秒与本图主/副武器最慢完整换弹时间加 0.5 秒中的较大值；旧版核心或读不到换弹数据时固定 3 秒。命中分、连击奖励、小计消失与淡出共用这个窗口；两次击杀间隔在窗口内时依次奖励 10、20、30、40、50 分，此后每次 50 分，窗口内无新得分后小计消失，最后 0.4 秒淡出。离关清零。F9 预览不加分。所有分数仅在本机显示。`KillCounter/Enabled` 可独立关闭显示，F7 隐藏界面不影响累计，F9 预览不会增加真实击杀。

### 击杀卡片

卡片第一行保留击杀图标、击杀类型与等级、怪物名和可选距离，第二行显示致死归因装备的方形 icon 与装备名，右侧可选最大生命值。支持主武器、副武器、近战、炮台与绊雷，以命中时的装备和部署物所有者为准。装备名优先 `ArchetypeName`，空时 `PublicName`，型号只用于提取短方括号变体。图标来自致死事件保存的装备 checksum 与游戏 `GearIconRendering` 路径，经异步缓存加载，加载中或缺失显示同一方形占位，不拉伸、不阻塞主线程。无法确认装备名时名称区留空，切换后手里拿的枪不会被当成击杀来源。主机确认的击杀卡片只使用本机命中时记录的同一敌人装备证据：TOA 客机收到主机确认的近战击杀时，此前命中已经记录到武器就保留，读不到近战槽的武器信息时只显示近战类别、不显示武器图标；主机确认本机枪械击杀时，若此前同一敌人的有效本地命中证据已记录致死武器，卡片使用该证据显示武器名与图标，不按确认时手里拿的武器猜测。没有有效本地命中证据时保留类别与方形占位，不凭空补图。F9 预览卡片同样读取本机当前主武器与副武器槽的装备归因、checksum 与图标路径，读不到时保留预览文字与方形占位。

客机在普通炮台、霰弹炮台或绊雷击杀时，卡片优先显示对应装备的贴图；没有可用贴图时，炮台与绊雷分别显示各自对应的简图，不留空白。只能确认是爆炸、无法确认具体爆炸种类时，卡片显示通用爆炸图标，不会标成绊雷。卡片图标与名称的显示兜底不改变击杀归属、计数和得分规则，其他画面与配置保持原样。

客机对同一敌人打出有效命中、但本机伤害累计还没跨过致死线（主机权威血量或伤害预测存在偏差）时，命中会记录该次命中的武器名、checksum、图标 key 与路径；主机确认来自本机、同一敌人生命、原因相符且相距不超过 750 毫秒时，卡片使用这份证据。主机爆炸原因只匹配地雷，炮弹、炮台、近战与预估升级规则保持不变。确认时手里拿的枪、其他敌人或其他玩家的击杀证据不会用于补图；命中证据过时、来源不符、生命复用、重复确认或无有效证据时显示占位。

距离与最大生命在开关开启时始终保留，主信息按可用宽度截断让位。卡片的显示名与距离上限在绘制时按最新配置和名字表重解析。默认最多同时显示三张卡片，`Layout/MaxCards` 可设 1–6，`Layout/BackgroundOpacity` 默认 0，文字保留深色阴影。卡片与下方得分提示由 `Card/Enabled` 控制，头顶图标由 `KillIcon/HeadEnabled` 独立控制。击杀卡片使用与 CombatPanel 结算页一致的本地装备名，例如「矛」「机关枪」「突击步枪 [TR]」，不显示装备分类和分隔符，无需安装 CombatPanel。

以下均为真实游戏内截图，不是效果图。旧版截图展示弱点伤害数字与尸体效果，当前卡片布局见上文。

![KillFeed 实机画面中的弱点击杀卡片、弱点伤害数字与尸体碎块](https://raw.githubusercontent.com/hawchou1995/HawChow-Mod-Assets/main/KillFeed-weakspot-kill-gameplay.jpg)

### 命中与击杀动效

`[HitMarker] HitAnimation` 默认 A 外扩，`KillAnimation` 默认 B 回弹，两者各自独立，忽略大小写与首尾空白，非法值分别回落 A 与 B，旧配置缺这两个键时按 A 与 B 绑定，不改写已有设置。部位命中画外层、击杀画红色内层，同一事件只出一个标记，未知部位只画红色内层。原 PNG 自定义资源与命中与击杀独立开关都保留。

默认动效由线条绘制。请保留 `Assets/icons/` 下的 `hitmark-normal.png`、`hitmark-weakspot.png`、`hitmark-armor.png` 和 `hitmark-kill.png`，模组用它们检查对应标记是否就绪。用自己的 PNG 覆盖同名文件后改为显示自定义图像。启动时若文件缺失或无法读取，对应事件会保留游戏原版提示。

`Size` 默认 64，作为动效的 1 倍基准，夹取 16–200。1080p 下普通、装甲、弱点命中与击杀按 20/22/24 与 26/28/30 像素绘制，命中 180 ms、击杀 340 ms。头顶击杀图标是另一条路径，不受这两个动效键影响。

### 伤害数字

护甲 `[6.75]`、普通 `24.35`、弱点 `81.2!` 使用同一套带描边的字形家族，尺寸、标记与语义色各不相同。数字短促弹出、向外弧线与淡出，默认存活 0.72 秒，同时最多 64 个。可观测时使用最终伤害结算，否则调用游戏自身的抗性与肢体与背击修正，做法参考 DamageAnalyzer。数值保留小数并包含过量伤害，不把所有命中取整。

开启 `DamageNumbers/Enabled` 后，`ShowShotgunDamageNumbers` 可独立开关霰弹枪弹字。`MergeShotgunPellets` 默认开启，一次开火内同一敌人的弹丸合并成一个数字，弹丸在后续帧陆续结算仍算同一枪，窗口上限 0.5 秒，距最后一颗 0.05 秒静默即提前结算，两次开火绝不合并。关闭时每颗弹丸各自立即显示，关闭 `ShowShotgunDamageNumbers` 则这些弹丸完全不显示，混合命中类型使用中性样式。

伤害数字只有在 `OnTakeDamage` 等游戏读数能确认本次本机命中触发轻或重硬直时才变浅绿 `#78DCA0`，证据不足保留原色。合并霰弹中若仅部分弹丸触发，显示如 `12 + 6`，只有后面的 6 为绿色，总伤害仍是 18。弱点、护甲、棱彩、档位描边及透明度保留各自设置。

弱点数字的颜色由 `DamageNumbers/WeakspotColor` 控制，默认深红 `#E5484D`，可写 `#RRGGBB` 或 `#RRGGBBAA`，非法值回落琥珀，保存后热重载。普通数字仍是中性的 `Ink` 白，护甲数字仍是固定的灰蓝 `[x]`，击杀卡片标题仍是琥珀色，三者都不受影响。整体不透明度由 `DamageNumbers/Opacity` 控制，默认 `1.0`，范围 0–1，越界夹取，`NaN` 与 `Infinity` 回落 `1.0`，与生命周期淡出相乘一次并同时作用于正文与描边。`0.5` 为半透明，`0` 完全不绘制，`1.0` 与更新前画面一致。写成 `#RRGGBBAA` 时弱点颜色自身的 alpha 仍只参与正文一次，描边不跟随该 alpha。

`DamageNumbers/ApproachEffect` 默认 `false`，数字在命中点浮现并按原公式上飘淡出，不汇聚不放大。改成 `true` 才启用朝玩家视点飞来，从命中点滑向准星或穿身而过，普通数字放大到 1.45×，棱彩放大到 2.45×，末段淡出并落在准星上方自己的槽位。

`DamageNumbers/FontWeight` 默认 `1`，范围 0–2。`0–0.5` 换成 Normal 字面并收细描边，`1` 保持默认 Bold 与 1.6 px 描边，大于 `1` 额外叠印笔画加粗本体并加粗描边，越界夹取，保存即热重载。

棱彩是材质效果，不是换色。触发棱彩的数字画成全息箔，由多向粉彩外圈、旋转浮雕高光与呼吸微光的核心组成。血条棱彩描边沿周长连续推进色相。`DamageFx/PrismaticThreshold` 默认 `60`，单次伤害严格大于阈值时该数字以 1.8 秒一圈的色相循环绘制，`60.0` 不触发、`60.01` 触发，`NaN`、负值与无穷不触发，写 `0` 关闭。`DamageFx/PrismaticEnabled` 默认 `true`，关闭后完全不画箔、不做棱彩轨迹与放大，按普通数字渲染。两者任一关闭即关闭，保存即热重载。棱彩数字的落点固定为准星上方 4 px，来袭方向按每个数字自己的种子在 ±34° 内随机。

档位由 `DamageFx/TiersEnabled` 控制，默认 `true`。本关累计伤害达到 `3000` / `5000` / `10000` / `20000` 时，伤害数字依次进入白、银、金、钻四档，取已达成的最高档。累计值按关卡重置，换关、重开、插件重载会清零，暂停、EMP 与改配置不会清零。四档阈值可分别编辑 `DamageFx/WhiteThreshold`、`SilverThreshold`、`GoldThreshold`、`DiamondThreshold`，保存即热重载。进档后所有伤害数字主体与外描边换成档位色，弱点与护甲改由 `!`、`[ ]` 与字号区分。棱彩开启且已进档时，内圈核心环仍保留档位色，只有光晕、浮雕与主体是箔色。`TiersEnabled = false` 会同时去掉档位主体色与档位描边，累计值仍照常记录。棱彩、档位与轨迹三个开关两两独立。

### 准星焦点血条

准星所指敌人上方会出现一条细条，显示名称、剩余与最大生命值以及一个目标标签。距离单独居中，名称和血量在细条上方同行居中，弱点或结沫与硬直在细条下方同行，宽度不足时状态分行。使用非胶枪装备时，标签保持为已配置的弱点部位与实时 `m_weakspotDamageMulti`，例如 `[孢子4×][头2×]`。手持 C-Foam 胶枪时，弱点标签替换为满足敌人当前 `GlueTolerance` 所需的完整结沫团数，例如 `[结沫*2]`，每发胶枪弹丸提供 3 个 C-Foam 单位，因此团数向上取整。1,000,000 的免疫哨兵值显示 `[结沫*免疫]`，读不出的容差省略，放下胶枪后恢复此前的弱点标签。结沫团数标签固定显示简体中文，不随 `General/Language` 切换，固定为暖琥珀橙 `#F2A65A`，没有配置键可以覆盖它。视线移开或有墙遮挡敌人时血条消失，关闭 `ShowName` 时名称、弱点标签与结沫团数一起隐藏，`ShowWeakspotPart` 只控制非胶枪模式的弱点标签，`ShowNumbers` 独立控制血量数字。

手持 C-Foam 胶枪瞄准敌人时，血条把弱点标签替换为该敌人所需的完整结沫团数，标签固定为暖琥珀橙 `#F2A65A`。

![实机截图 手持 C-Foam 胶枪时准星血条在敌人名后显示橙色结沫团数 [结沫*2]](https://raw.githubusercontent.com/hawchou1995/HawChow-Mod-Assets/main/KillFeed-cfoam-healthbar-1.2.8.png)

换回普通武器后，同一位置恢复弱点部位与实时倍率标签，默认红色。

![实机截图 使用普通武器时准星血条在敌人名后显示红色弱点标签 [头3×]](https://raw.githubusercontent.com/hawchou1995/HawChow-Mod-Assets/main/KillFeed-weakspot-healthbar-1.2.8.png)

血条名称与血量在同一行，整组对准血条中心，只显示其中一项时单独居中。确认死亡时例如「小白 已击杀  0 / 20」，下方状态清空，保持 0.30 秒后淡出 0.15 秒。Head 模式避开投影轮廓及准星，优先上置，必要时侧置或隐藏。标签会测量自身宽度，在窄屏上截断过长名称，保持在 10%–46% 的屏幕高度带内。默认 5 px 细条、12 px 标签与 55% 整体不透明度，不带面板。填充在 66% 以上使用基础 `FillColor`，66% 及以下切换为 `FillYellowColor`，33% 及以下切换为 `FillRedColor`，两个切点与各档颜色都可编辑。

`EnemyBar/ShowStaggerLine` 在血条下方居中显示浅绿 `四肢 40 · 躯体 50 · 阈值 80`。肢体与躯体各取已确认、未毁可破部位的组内理论最大值 `m_healthMax`，断肢硬直反应为 Micro、Light 或 Heavy 时才显示。普通阈值直接取 `DamageUntilHitreact`，不减累计值。缺失项省略，全空时不占位。

准星焦点血条的描边由 `EnemyBar/FocusOutlineEnabled` 控制，默认 `true`。准星射线落在敌人背部时描边为橙色 `#FF8A1E`，落在弱点 limb 时为红色 `#E5484D`，两者同时成立时为棱彩。厚度 `clamp(BarHeight × 0.30, 1, 3)` 像素，跟随血条自身的淡入淡出，关闭后不新增任何绘制。

### 命中与击杀音效

内置 Battlefield 风格的反馈音，在本机玩家命中与击杀时播放。三套风格 `HitSound/Style` 为 `BF1`、`BF5`（默认）与 `BF6`，非法值回落 `BF5`。音效以 PCM WAV 内嵌在 DLL 里，不需要额外下载。命中分普通、弱点、护甲三种，击杀按血量档位 MINOR、ELITE、BOSS 各一套，飞行击杀与装甲飞行击杀在各自档位上叠加飞行与装甲音色且档位仍可辨。音源只对这些类别提供风格变体，其余类别统一使用 `bf5` 文件，弱点与装甲命中音以及飞行与装甲飞行击杀音由截取或固定比例混合派生。

血量档位按敌人整体 `HealthMax` 划分，默认 `<120` 为 MINOR、`120–<1000` 为 ELITE、`>=1000` 为 BOSS。BOSS 线就是 `KillIcon/HeavyHealthThreshold`，`KillIcon/MinorHealthThreshold` 是另一条可热重载的分档线。旧配置把重型线设在 `<120` 时保持该值，低于它是 MINOR、达到它就是 BOSS，ELITE 区间为空。飞行身份来自 `EnemyBehaviorDataBlock.IsFlyer`，装甲身份来自敌人自身的护甲部位，与最后一次打中的部位无关。

默认保留原版命中提示音。将 `HitSound/MuteVanillaIndicator` 设为 `true` 只会静音 `BULLETHITENEMYINDICATOR`、`BULLETHITENEMYLOCALINDICATOR`、`BULLETHITENEMYWEAKSPOTLOCALINDICATOR` 三个提示事件，不影响冲击音或敌人语音，该设置与模组音效开关相互独立。`HitSound/Volume` 默认 `0.8`，`HitSound/MinIntervalSeconds` 默认 `0.05`，命中与击杀各自独立节流。新安装时 `HitSound/Enabled = true` 而 `HitEnabled = false`、`KillEnabled = false`，将分路设为 `true` 即可单独开启相应音效，升级会沿用已有配置。

### BFV 击杀图标与命中标记

击杀反馈默认画在敌人头顶。本地确认击杀时按 `KillPresentation.Tier` 显示 BFV 击杀图标，MINOR 为 `light` 白骷髅，ELITE 为 `medium` 橙骷髅，BOSS 为 `heavy` 红齿轮。BOSS 线仍是 `KillIcon/HeavyHealthThreshold`，默认 `1000`，夹取 1–1000000000，`NaN` 回落 1000，保存即热重载，判定读敌人自己的 `HealthMax`，不写死任何敌人 ID。想回到旧版卡片式击杀提示，把 `KillIcon/Display` 改成 `Card` 即可，大小写不敏感，保存即生效，尺寸、位置、生命、背景透明度、距离与血量显示一律保持原样。

世界受击点标记随游戏上报的命中点投影。普通为白色断 X，装甲为冰蓝折角，弱点为琥珀双刻，击杀保留对应外层并加朱红内层，无法确认部位时只画内层。同一事件只播一次，头顶击杀图标独立。`HitMarker/Enabled`、`HitEnabled` 和 `KillEnabled` 控制总开关与两个通道，关闭通道、资源未就绪、相机为空或非有限投影、友伤及未确认装甲的零伤害命中保留原版反馈。只有同一次 `Dam_EnemyDamageLimb.ShowHitIndicator` 调用真实附带 `hitArmor` 上下文确认、且与仍活动的同次伤害作用域 limb 指针、帧和位置都吻合，或在完全没有本地伤害作用域时与同一次仍活动 limb 调用的坐标、命中/死亡分支和 `hitArmor` 完全一致，零伤害/装甲命中才会替换为自定义护甲线条；命中身份直接复用同一次匹配返回的作用域 id，嵌套/相邻命中不会互借身份或证据。

只针对同调用确证的本地炮台处理原版准星命中/击杀线：本机炮台经 `SentryGunInstance_Firing_Bullets.FireBullet` 与 `UpdateFireShotgunSemi` 的短生命周期作用域按炮台所有者本地归属确证，不把 `doDamage`/`isMaster` 当本地，嵌套与异常由栈和终结器清理。客机在可选插件 `randomuserhi-KillIndicatorFix` 收包直达 limb 调用期间，仅在客机且无矛盾本地伤害作用域或本地手持武器上下文时，以只读缓存的 `KillIndicatorFix.Patches.Kill.sentryShot` 与同一 limb 调用的 `hitArmor`、`willDie`、世界坐标建立同调用证据，不写外部字段、不改收包、不依赖外部程序集；未加载或结构不匹配时保持普通行为。兼容识别按程序集/类型/字段及 `RecieveBytes_Prefix` 的 `SNetwork.SNet_Replication.RecieveBytes` 补丁结构，不按版本号判断。两个 GUI 入口在通道、主开关与 HUD 有效时，屏内有效命中/击杀继续绘制自定义并压制原版；炮台直接 `noDamage` 无真实 `hitArmor` 凭据时绝不伪造成装甲，但压住原版橙线不绘制；明确的有限离屏/背后投影对炮台命中与击杀均压制原版线且不额外显示。相机为空、非有限值、资源不可用、队列异常等真正失败、开关关闭、友伤、普通枪与非炮台保持原有保底。炮台事件与普通/未知回退分别使用独立诊断预算：炮台记录 `[HITMARKER] sentry;frame=...;source=fire-bullet|shotgun-semi|client-dispatch;kind=hit|kill;blocked=...;drawn=...;reason=...`，回退记录 `[HITMARKER] fallback;reason=...;kind=...;frame=...;source=unknown|remote-fire-bullet|remote-shotgun-semi;blocked=false`。新档 `ColorNormal`、`ColorWeakspot`、`ColorArmor`、`ColorKill` 依次为 `#F5F9FA`、`#FFB548`、`#71D8F4`、`#FF554E`，旧档保留自定义颜色和透明度。

插件仅在本机使用的辅助方法不向 IL2CPP 暴露，只保留游戏实际调用的入口。若自定义命中/击杀准星提示的注册或挂载失败，只关闭这一项自定义提示并回到游戏原版提示，不影响击杀卡片、评分、击杀计数、敌人血条、其他界面与联机。炮台命中/击杀准星处理与原有画面、图标、配置、GUID 均保留。

界面刷新减少重复读取：击杀卡片的文字排版与截断结果、准星血条的布局，在内容、尺寸与设置没有变化时复用上一帧结果，屏幕尺寸、配置项与击杀图标状态每次刷新只读取一次。卡片与血条的显示、文字截断与布局保持一致。

头顶锚点在击杀瞬间冻结。世界锚点取敌人真实头部 limb 再向上 `KillIcon/HeadGapMetres`（默认 `0.30` m），血条开着且为 Head 模式时叠加 `EnemyBar/HeadOffsetMetres`，血条为 Screen 模式或关闭时仍在怪物头顶。锚点只在本地致死 credit 那一刻取一次，之后不再逐帧重读活体或尸体头部，只随相机重投影，尸体倒地不会把图标拖着下滑。头部不可读时改用致死伤害事件已携带的世界坐标并抬同样的间隙，无任何可用锚点时不绘制并回退卡片，绝不跳到屏幕中心。相机后方、屏幕外、无相机时不绘制。`KillIcon/HeadLifetime` 默认 `2.2` s，`HeadMaxIcons` 默认 `6` 且上限 12，`KillIcon/Opacity` 默认 `0.5`，切关与重生即清空。

同档区分普通飞行与装甲飞行时形状优先。普通飞行在图标下方加翼形 chevron，`KillIcon/FlyerColor` 默认 `#8FD3E8`，装甲飞行加空心装甲板，`KillIcon/ArmorFlyerColor` 默认 `#E6AB57`，地面击杀没有徽记。卡片模式下图标角上也带同一个徽记。

### 尸体反馈与消融

所有敌人死亡都通过 typed 的 `EnemyAgent.OnDead` 与 `Dam_EnemyDamageBase.InstantDead` 钩子调度，且仅在游戏处于 `InLevel` 时进行，因此炮台击杀、队友击杀等非本地来源也能获得本地的外观爆裂，击杀卡片仍只显示本地来源。队列在离开关卡时清空。致命本地命中在采样爆裂强度前记录，其他来源使用中性强度 0.5。

击飞预算默认最小 12 m、最大 18 m，最小值钳制在 12–20 m，最大值钳制在最小值到 30 m，绝对上限 40 m。布娃娃查找会重试到爆裂截止时间，尸体沿径向击飞。每具尸体尝试 3–7 个分离的原生爆裂特效与 2–6 个可破坏身体部位。爆裂默认在死亡排程后 0.1 秒触发，可配置 0.1–1.5 秒。爆裂后尸体保持可见与物理状态 0.75 秒，随后冻结刚体、禁用碰撞体并隐藏渲染器。若其他清理模组先把敌人根节点移出场景，KillFeed 使用缓存的死亡位置播放爆裂、释放碎块并提前回收租用的物理。

`Corpse/ExplosionFx` 默认 `false`，相对更早版本这是默认行为变更。该键只关闭原版 `FXC_FlyerDeath` 爆裂特效与爆炸音效，击飞、断肢、碎块、爆裂后隐藏与租约回收、死亡统计都不受影响。想要保留旧观感请在 `HawChow.GTFOKillFeed.cfg` 中手动写 `ExplosionFx = true`。

`Corpse/FadeEffect` 默认 `true`，优先接续游戏已启动且能确认属于同一具尸体的原生速溶，把剩余动画压到最多 0.5 秒。共享池不可用时可尝试启动游戏自身的速溶协程，不能安全播放则按原定时限隐藏。开启时 KillFeed 只对能够安全绘制的尸体部件播放淡出，带阴影注册组件的部件与已有衰减副本不会被复制，优先改用同一具尸体上的安全部件，找不到就按原清理时间隐藏，不需要关闭全局阴影或改动相机设置。池有实例但全忙时短暂退避，池总数为零时不反复重试。检测到 MemoryLeakFix 的蒙皮延迟回调或第三方接管 `Decay.Play` 时，KillFeed 在查找淡出对象前让位，尸体按原时限隐藏。其他模组提前隐藏尸体时，刚体可能移动但画面看不到。淡出只是视觉附加项，失败即回退为原有的爆裂后快速隐藏，不影响击飞、断肢、碎骨时序。

### 倒地队友标记

倒地队友头顶会出现一枚深红单字标记，默认「菜」，可在配置里四选一。「菜」对应 `Cai`、「鶸」对应 `Ruo`、「死」对应 `Si`、「殺」对应 `Sha`。队伍来自 `PlayerManager.PlayerAgentsInLevel`，倒地判据是 `PlayerLocomotion.PLOC_State.Downed`，头部锚点优先用原版头顶名字牌，退化到颈部骨与眼位，本机玩家由 `PlayerManager.IsLocalAgent` 排除。标记跟随 3D 世界位置投影，按本地玩家到该队友的真实距离缩放，1080p 下 8 m 为 30 px，最近封顶 41 px，最远收紧到 26 px，并整体随分辨率缩放、再受屏幕高度 5% 上限约束。视角后方、出屏、超过 `MaxDistanceMetres`、目标销毁或状态读不出的目标一律跳过，不夹到屏幕边缘。复活、离队、槽位换人、空名单、离关重进都会收敛或清空缓存，不逐帧扫场景、不做每帧 raycast、不新增 Harmony 补丁，也不发送网络包。

图标是插件目录里的四张透明 PNG `Assets/icons/teammate-downed-{cai,ruo,si,sha}.png`，由 `TeammateMark/Icon` 四选一。`TeammateMark/CustomIconPath` 支持双轨路径，以盘符或根开头的值按本机绝对路径使用，其他任何值按相对 `Assets/icons` 目录解析。UNC 与网络路径会被拒绝。文件内容或路径变化会自动发现并热重载，探测与读取在后台任务完成，遇到锁定、半写、坏 PNG 或错误路径时保留上一张有效贴图，从未成功过则回退内置字形文字绘制，并按失败次数指数退避重试。

![倒地队友头顶的「鶸」标记（实机）](https://raw.githubusercontent.com/hawchou1995/HawChow-Mod-Assets/main/images/KillFeed-teammate-mark-ruo-1.2.12.png)

![倒地队友头顶的「菜」标记（实机）](https://raw.githubusercontent.com/hawchou1995/HawChow-Mod-Assets/main/images/KillFeed-teammate-mark-cai-1.2.12.png)

`TeammateMark/HideDuringEMP` 默认 `false`，EMP 期间继续显示。只有改成 `true` 时才会反射读取可选模组 `Inas07.EOSExt.EMP` 的状态，没有该模组、类型被改名、实例为空或调用抛异常都按无 EMP 处理，不 patch 第三方，也不影响其他 HUD 的 EMP 行为。

### 敌人名称与操作

已把 Hikaria DamageAnalyzer 的名称组作为默认值内置，未被规则匹配的 MOD 敌人保留其自身的游戏数据块名称。自定义名称从 `HawChow.KillFeed.EnemyNames.json` 加载，保存后无需重启即可重载。插件 `.cfg` 同样被监视，文件保存稳定后所有配置项在主线程重载，无需重启。

F7 切换 HUD 显隐，击杀卡片、焦点血条与倒地标记共用。F9 预览两张卡片与全部三类命中数字，不触发尸体特效，也不增加真实击杀。两个按键都能在 `Input` 节改成其他键或设为 `None` 关闭。

## 配置

安装并启用 HawCore 时，KillFeed 的全部配置统一读写 HawCore 全局配置目录中的 `KillFeed.cfg`，每个用户档共享，总开关改为 HawCore 的 `[模组管理] 启用模组`。首次启用沿用旧版 `General/Enabled` 的值且不覆盖已有全局文件。敌人名称文件 `HawChow.KillFeed.EnemyNames.json` 同样优先读写全局目录。未安装 HawCore 时回退到按档位的 `BepInEx/config/HawChow.GTFOKillFeed.cfg` 与 `BepInEx/config` 中的名称文件。升级不会覆盖已有配置值，所有配置项保存后无需重启即可热重载，持久显示项下一帧生效，瞬时事件在下一个事件生效。

- `模组管理` 节包含 `启用模组`（仅 HawCore 启用时的总开关，位于全局 `KillFeed.cfg`，由 HawCore 模组设置统一管理并实时生效）。
- `General` 节包含 `Enabled`（默认 `true`，未安装 HawCore 时的总开关）与 `Language`（默认 `zh`）卡片文字语言。
- `Card` 节包含 `Enabled`（`true`）、`ShowEnemyMaxHealth`（`true`）与 `ShowDistance`（`true`）。
- `KillCounter` 节包含 `Enabled`（`true`，热重载，只控制新计数显示）。
- `KillIcon` 节包含 `Display`（`Head` 或 `Card`）、`HeadEnabled`（`false`）、`HeadGapMetres`（`0.30`）、`HeadLifetime`（`2.2`）、`HeadMaxIcons`（`6`，上限 12）、`Opacity`（`0.5`）、`HeavyHealthThreshold`（`1000`）、`MinorHealthThreshold`、`FlyerColor`（`#8FD3E8`）与 `ArmorFlyerColor`（`#E6AB57`）。
- `HitMarker` 节包含 `Enabled`、`HitEnabled`、`KillEnabled`、`HitAnimation`（默认 A）、`KillAnimation`（默认 B）、`Size`（`64`，16–200）、`ColorNormal`（`#F5F9FA`）、`ColorWeakspot`（`#FFB548`）、`ColorArmor`（`#71D8F4`）与 `ColorKill`（`#FF554E`）。
- `HitSound` 节包含 `Enabled`（`true`）、`HitEnabled`（`false`）、`KillEnabled`（`false`）、`HitVolume`（`0.4`）、`KillVolume`（`0.4`）、`Volume`（`0.8`）、`Style`（`BF5`，支持 `BF1`、`BF5`、`BF6`）、`MuteVanillaIndicator`（`false`）与 `MinIntervalSeconds`（`0.05`，0.02–3.0）。
- `Layout` 节包含 `MaxCards`（`3`，1–6）、`IconSize`（`46` px，26–76）、`CardLifetime`（`2.6` 秒）、`FadeSeconds`（`0.45` 秒）、`HorizontalOffset`（`0`）、`VerticalOffset`（`0`）、`MaxDistance`（`999`，超过时显示为 `<数值>m+`）与 `BackgroundOpacity`（`0`，0–0.9）。
- `DamageNumbers` 节包含 `Enabled`（`true`）、`ApproachEffect`（`false`）、`ShowShotgunDamageNumbers`（`true`）、`MergeShotgunPellets`（`true`）、`FontSize`（`27`，16–42）、`FontWeight`（`1`，0–2）、`Lifetime`（`0.72` 秒，0.35–1.2）、`WeakspotColor`（`#E5484D`）与 `Opacity`（`1.0`，0–1）。
- `DamageFx` 节包含 `PrismaticEnabled`（`true`）、`PrismaticThreshold`（`60`，`0` 关闭）、`TiersEnabled`（`true`）以及 `WhiteThreshold`、`SilverThreshold`、`GoldThreshold`、`DiamondThreshold`（默认 `3000` / `5000` / `10000` / `20000`）。
- `Corpse` 节包含 `Enabled`（`true`）、`ExplosionFx`（`false`）、`FadeEffect`（`true`）、`Launch`、`Dismember`、`Chunks`、`BurstVisual`、`BurstSound`、`ExplosionDelay`（`0.1` 秒，0.1–1.5）、`TravelScale`（`1.0`，0.5–1.5）、`MinLaunchDistance`（`12` m，12–20）与 `MaxLaunchDistance`（`18` m，0.5–30，不小于最小值）。
- `TeammateMark` 节包含 `Enabled`（`true`）、`Icon`（`Cai` 菜，可选 `Ruo` 鶸、`Si` 死、`Sha` 殺）、`CustomIconPath`（`""`）、`RefDistanceMetres`（`8`，1–30）、`MinPixels`（`26`，13–96）、`MaxPixels`（`42`，13–96）、`MaxDistanceMetres`（`60`，1–500）、`HeadClearanceMetres`（`0.05`，0–2）、`HideDuringEMP`（`false`）与 `LogMarks`（`false`）。
- `EnemyBar` 节包含 `Enabled`、`MaxDistance`（`60` m，5–300）、`Anchor`（`Head` 或 `Screen`）、`HeadOffsetMetres`（`0.12`，0–2）、`ScreenAnchorFraction`（`0.30`）、`VerticalOffset`（`-8`）、`MinScreenFraction`（`0.10`）、`MaxScreenFraction`（`0.46`）、`BarWidth`（`200`，90–420）、`BarHeight`（`5`，2–16）、`Opacity`（`0.55`，0.15–1）、`NumberSize`（`12`，8–22）、`YellowThresholdPercent`（`66`）、`RedThresholdPercent`（`33`）、`ShowName`、`ShowNumbers`、`ShowWeakspotPart`、`ShowStaggerLine`、`FocusOutlineEnabled`（`true`）、`LogFocus`（`false`）、`NameColor` / `HealthTextColor` / `FillColor`（`#E8ECEB`）、`WeakspotColor` / `FillRedColor`（`#EF4C4C`）、`FillYellowColor`（`#E6B84C`）、`GhostColor`（`#A8B0B2`）、`TrackColor`（`#161A1C`）与 `BorderColor`（`#0B0E10`）。颜色接受 `#RRGGBB` 或 `#RRGGBBAA`，非法字符串回落到默认值，`Opacity` 与配置的 alpha 相乘，红色阈值上限为黄色阈值。
- `Input` 节包含 `ToggleKey`（`F7`）与 `PreviewKey`（`F9`）。

倒地标记「菜 / 鶸」字形使用 Yuji Syuku Regular（Kinuta Font Factory，Copyright 2021 The Yuji Project Authors，SIL Open Font License 1.1）。包内只分发已栅格化的 PNG 与该字体的 OFL 许可全文，不分发字体文件本身，未使用任何第三方游戏纹理。卡片呈现参考 Deep Rock Galactic 中的 Battlefield V Kill Feed 风格，原生爆炸参考 Localia / MoreCorpseExplosions，伤害参考与默认名称数据来自 Hikaria / DamageAnalyzer（Tuesday1028/GTFO_DamageAnalyzer），浮字实现参考 dakkhuza / DamageNumbers，排版与动效参考 Brotato，设计纪律参考 Leonxlnx / taste-skill。独立实现，运行时不依赖这些模组。

## 限制

- 包依赖为 `BepInEx-BepInExPack_GTFO-3.2.4` 与 `HawChow-HawCore-1.3.28`。主机与接收方都支持新版击杀归属并完成握手时共享权威击杀判定，旧版主机或缺少新版核心时保留原有统计与本地估算，并非所有对局都生效。核心累计积分与动态连击窗口同样只在支持的新版核心存在时生效，旧核心回退本地统计与固定 3 秒窗口。
- 敌人血量在客机优先读取可选前置 HawCore 提供的主机快照，缺失或过期时回退本地血量；本机是主机时直接读取本地原生 `Damage.Health/HealthMax`，不查询客机握手接口，也不会误报主机快照缺失，但仅在原生读数有限、生命非负、最大生命有限且大于 0 时采用，负值、NaN 或无穷大会回退且不会标为可信。本地来源在有 DamageSync 时标为 DamageSyncCompat，否则为 LocalFallback，主机原生读数同样按本地来源标注，不冒充远端主机快照。DamageSync 仅作为可选兼容来源，不再是包依赖。房主迁移后，新主机完成一次伤害结算前客机血条可能停留在旧值。
- 血条部分按设计只读，不调用伤害，也不写入敌人血量或任何游戏状态。本插件自身不含自定义网络通道，不增加伤害、不与队友同步、不发送网络破坏包，通过 Harmony 订阅伤害与死亡事件做本地观测。
- 尸体淡出在第三方接管 `Decay.Play`、MemoryLeakFix 延迟回调、暂停、池不存在或全忙时让位或回退为按时隐藏，不移除第三方补丁，也不干预游戏自己的播放。
- 客机估算与权威回填依赖游戏死亡确认与共享结果，估算档位带有 `~` 标记，可能漏计或误归属。
- 炮台相关判定只认同一次调用确证的本地炮台，远端玩家或关卡生成的炮台不会被当作本地归属；未确认装甲或伤害上下文的零伤害命中保留原版反馈，原有伤害、计分、音效与头顶图标逻辑不变。可选插件 `randomuserhi-KillIndicatorFix` 的兼容按程序集字段与分发结构识别，不按版本号，未安装或结构不匹配时保持原有普通行为。
- 界面刷新复用只减少重复读取，不改变卡片与血条的显示、文字截断与布局，不代表实机帧率提升。
- 主机确认的卡片武器归因与图标补全只依据本机对同一敌人命中时记录的有效装备证据，不改变主机确认协议、网络通道与依赖；缺少有效证据时显示类别与方形占位。
- 卡片显示兜底只使用本机已观察到的对应工具事件或同一敌人生命的装备证据，不使用确认时手里拿的武器、其他敌人或其他玩家的记录。
- 炮台、绊雷和通用爆炸卡片图标的显示兜底只在本机观察到对应工具事件或同一敌人生命的爆炸证据时生效，无法确认具体爆炸来源时只显示通用爆炸图标，不会标成绊雷；不改变击杀归属、计数、得分规则与依赖。
