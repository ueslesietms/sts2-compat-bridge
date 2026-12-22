# STS2 Compat Bridge

简体中文 | [English](README.en.md)

让装了**不同 mod** 的玩家能在《杀戮尖塔 2》里一起联机的兼容桥（Harmony 补丁 mod）。

> 实测版本：游戏 v0.115.0（Linux / Windows 各一台、两边 mod 列表不同的双人联机已跑通）。
> **两边桥的协议版本必须一致**（`BridgeManifestMessage.CurrentProtocolVersion`，当前 v3）：协议号相同的话，不同构建 / 不同 commit 的 DLL 也能互相连接；协议号不同会在日志报 `protocol version mismatch` 并忽略对方名单。加协议字段之前的旧构建与当前协议不互通，请使用同一协议版本的 DLL。

## 安装

把下面两个文件放到 `<游戏目录>/mods/Sts2CompatBridge/`，然后重启游戏：

```
Sts2CompatBridge.dll
Sts2CompatBridge.json
```

（自己从源码编译的话，`dotnet build` 会自动拷到这里，不用手动放；见下面「编译」。）

目录位置示例：

- Linux：`~/.local/share/Steam/steamapps/common/Slay the Spire 2/mods/Sts2CompatBridge/`（或你实际 Steam 库里的 `steamapps/common/Slay the Spire 2/mods/Sts2CompatBridge/`）
- Windows：`C:\Program Files (x86)\Steam\steamapps\common\Slay the Spire 2\mods\Sts2CompatBridge\`
  （如果 `mods` 是指向别处的 junction，写到真实目标目录里即可）

启动后日志里出现 `[Sts2CompatBridge] initialized` 就说明加载成功了。

## 编译

需要 .NET 9 SDK（首次构建会还原 `Godot.NET.Sdk 4.5.1` 与 `Krafs.Publicizer` 等 NuGet 包，需联网）。

```bash
# 指定游戏目录（三选一）：命令行参数、环境变量、或默认 Steam 路径
dotnet build -p:Sts2Path="/path/to/Slay the Spire 2"
# 或
STS2_PATH="/path/to/Slay the Spire 2" dotnet build
```

默认会按各平台常见 Steam 路径查找游戏；找不到 `sts2.dll` 时会直接报错并提示传 `-p:Sts2Path`。路径没有写死在工程里。游戏不在默认位置时，也可以在项目根目录建一个 `local.props`（已 gitignore）写 `<Sts2Path>...</Sts2Path>`，IDE 和命令行都会读取。

编译完成后默认会自动把 `Sts2CompatBridge.dll` + `Sts2CompatBridge.json` 拷到 `<Sts2Path>/mods/Sts2CompatBridge/`（不想要自动拷就加 `-p:AutoInstallMod=false`）。编译产物在：

```
.godot/mono/temp/bin/Debug/Sts2CompatBridge.dll
```

## 它做了什么

握手时游戏会校验版本、mod 列表（`id-version`）和模型库 hash；进局后还会持续比对战斗状态 checksum，并且很多表是「按安装的 mod 排序后的位置」发号的。mod 集合不同就会连不上或者序列化错位。桥主要处理这几层：

1. **内容哈希寻址**（`MappingPatches`）
   `ModelIdSerializationCache` 里 category / entry / property / epoch 的 netId 从「排序位置」改为「名字的 32 位内容哈希」，位宽强制 32 位，与装了哪些 mod 无关；未知 id 回退 `NONE`/`__unknown`。BaseLib 的 `SavedSpireField` 在 `Init` 之后才注入属性名，桥会按 hash 动态注册并同步。

2. **握手放行与名单伪装**（`BridgeNetPatches`）
   `PeerVersionInfo.LocalDefault` 清空 mod 名单、hash 置常量；`HandshakeManager.TryReadHandshakeMessage` 把 `VersionMismatch` / `ModMismatch` 放行。连接后双方通过自定义消息 `BridgeManifestMessage`（id 54）交换：协议版本号、角色列表、mod 名单、BaseLib 扩展存档条目列表；收到的协议版本号不一致会报 `protocol version mismatch` 并忽略该 peer 的名单。host 会转发各客户端的 manifest（支持 3 人以上）。

3. **内容过滤（按全体共有 mod 交集）**（`ContentFilterPatches`、`ContentFilterListsPatches`、`ContentFilterGapPatches`）
   只要某个 mod 不是所有 peer 都有，它的内容就从本局里被过滤掉，保证两边池子/RNG 一致：
   - `ModelDb` 各集合（角色、共享事件/远古/池、Acts/ActsByIndex、AllCards/Relics/Potions、AllEvents/Encounters/Ancients、各种 Pool、Modifiers 等）
   - `CardPoolModel.AllCards` / `RelicPoolModel.AllRelics` / `PotionPoolModel.AllPotions`
   - `ActModel` 的遭遇/事件/远古（`GenerateRooms` 里替换为过滤版）
   - `UnlockState.Characters` / `SharedAncients`、`RestSiteOption.Generate`、`ModelDb.AllPowers` / `Monsters`
   - BaseLib `CustomContentDictionary` 的自定义角色/遭遇/远古/事件/act 列表、三个共享池 patch 的列表、`ModHelper._moddedContentForPools`
   - 大厅与开局 `ModifierModel` 列表（`StartRunLobby.BeginRunForAllPlayers/BeginRunLocally`、`RunState.CreateForNewRun/CreateShared`）——某些 mod 的前缀会往 modifiers 里再塞自己的修饰符，也会被滤掉
   - BaseLib `ModHelper` 的 run/combat hook 订阅者按声明程序集过滤（例如某些 mod 注册的 run/combat hook 订阅者）
   - `MessageTypes` / `ActionTypes`：原版类型保持 0..N 固定 id，桥的类型紧随其后，其它 mod 的类型只收录「全体共有 mod」的并按 (mod id, FullName) 排序，名单变化时重建（字段引用原子替换）

4. **角色禁用与提示**（`CharacterFilterPatches`）
   非共有 mod 的角色在选人界面锁住并给出提示文案（运行时注入 `main_menu_ui` 的 `STS2BRIDGE.CHARACTER_UNAVAILABLE*`）；随机角色池过滤掉被禁角色；`StartRunLobby.SetLocalCharacter` / `ChangeCharacter` 拦截绕过。

5. **BaseLib 扩展存档协调**（`ExtendedSaveReconciler`）
   `ExtendedSaveHandlers<,>.RegisteredSaves` 是按条目顺序写「bool + 载荷」的流，桥在 manifest 里交换两边已注册的条目 id，各自裁到全体交集，断线后还原。
   发送读档/重连响应（`ClientLoadJoinResponseMessage` / `ClientRejoinResponseMessage`）和大厅加入响应前，桥会先把本端 manifest 单播给对端（`LoadRunLobbyManifestFirstPatch` 等 prefix），保证对端先按交集裁好扩展存档列表，再反序列化带 `SerializableRun` 的包；否则两边列表长度不一致会导致流错位（`Unknown ModelId` + `OutOfMemoryException` 丢包 → 读档联机超时）。

6. **其它容错**
   - `ChecksumPatches`：有联机 peer 时跳过 `ChecksumTracker` 比对（单边独有属性导致序列化字节不同会误报分叉踢人），单人不受影响。
   - `EnumWidthPatch`：把所有 int 枚举的 `MaxEnumValueCache` 预填成 `int.MaxValue`，`WriteEnum/ReadEnum` 恒 32 位，防止 BaseLib CustomEnum 的大哈希值被截断。
   - `NetworkSafetyPatches`：`NetMessageBus.TryDeserializeMessage` 加 Finalizer（异常丢包不崩）；BaseLib `CustomMessageWrapper` 未知 custom key 不再抛 `KeyNotFoundException`。

7. **接口兼容**：桥的 manifest `affects_gameplay: false`，不注册任何模型；无 peer 时（单机）所有过滤直接透传，不影响原版行为。

8. **强制尝试加入好友**（`ForceJoinPatches`）
   「多人游戏 → 加入好友」列表除了 Steam 报的开放大厅好友，还会列出三类额外好友：① 正在玩 StS2 但没有可加入大厅的好友（私人/已关闭/进行中的大厅）；② 显示为离线的好友（其中可能有人用隐身模式在线并开着房间——Steam 对隐身好友会隐藏游戏/大厅信息，也没法查对方的游戏库/库存，只能列出来点击强制尝试）；③ 其余所有 Steam 好友（在线但没在玩 StS2 等），折叠在「＋ 展开所有好友（N）」一行里。离线好友和其余好友都默认折叠（分别有「＋ 展开离线好友（N）」和「＋ 展开所有好友（N）」一行，点一下展开、再点收起）。这类好友（离线/隐身的名字显示为灰色）的按钮右上角会挂一个黄色的「!」小标并带悬停说明；点下去会跳过 Steam 大厅直接 P2P 连到对方 Steam ID；主机端接受 Steam 好友的直连（不在大厅里也放行），已进局的玩家断线后也能靠它直接重连。无大厅的直连断开时不会因 `LeaveLobby` 空引用报错。

9. **角色选择按钮同步与占位角色**（`CharacterSyncPatches`）
   manifest（协议 v3）会附带每个角色的本地化名字、简介和所属 mod（以及玩家名）。选人界面会为对方有、本机没装 mod 的角色补一个带「?」占位符号的按钮：点开显示该角色的真实名字和简介、需要安装的 mod（名字 + id）、以及大厅里已安装该 mod 的玩家列表（本地玩家标「（你）」）；本机有但对方没装而被锁住的角色也同样显示这些信息。占位按钮不可选择 / 不可出发，避免把本机不存在的角色带进大厅或存档。

## 不保证 / 已知限制

- 只过滤**内容模型**。如果对方装了直接改**本体逻辑/数值**的 Harmony 补丁 mod（比如改卡牌伤害、改奖励生成），桥管不到，可能出现状态分叉。
- 旧存档/重连读档支持读档并要求存档里不含对方未装 mod 的独有内容；若有（卡组/遗物里有对方没有的 mod 内容），未知条目会回退 `NONE`，不保证能正常跑。
- 选角界面、战斗界面等都基于原版 UI 打补丁；游戏更新到新版本后可能需要适配。
- 目前仅实测过 v0.115.0。

## 源码结构

```
BridgeCode/
  MainFile.cs                       [ModInitializer] 入口：初始化各组件 + Harmony.PatchAll
  Util/StableHash.cs                FNV-1a 32 位确定性哈希
  Bridge/BridgeSession.cs           会话状态：peer 名单、内容许可、事件
  Bridge/BridgeManifestMessage.cs   manifest 网络消息
  Patches/MappingPatches.cs         ModelId 内容哈希寻址 + 属性动态注册 + 位宽
  Patches/BridgeNetPatches.cs       握手、manifest 交换、LocalDefault 伪装
  Patches/MessageTypePatches.cs     MessageTypes / ActionTypes 重建（按共有 mod）
  Patches/CharacterFilterPatches.cs 选角禁用、提示、随机池、选人 guard
  Patches/ContentFilterPatches.cs   ModelDb / 池 / act / UnlockState 等 getter 过滤
  Patches/ContentFilterListsPatches.cs  BaseLib 列表裁剪 + 大厅 modifiers 过滤
  Patches/ContentFilterGapPatches.cs    补漏过滤点 + hook 订阅者 + CreateForNewRun
  Patches/ExtendedSaveReconciler.cs BaseLib 扩展存档条目交集裁剪
  Patches/ChecksumPatches.cs        联机时跳过 checksum 比对
  Patches/EnumWidthPatch.cs         枚举位宽强制 32 位
  Patches/NetworkSafetyPatches.cs   反序列化容错 + custom message 容错
  Patches/ForceJoinPatches.cs       强制尝试加入好友：好友列表补全 + 直连 P2P + 主机放行
  Patches/CharacterSyncPatches.cs   对方独有角色占位按钮 + 名字/简介/mod/已安装玩家展示
```

## 排错

日志位置：

- Linux：`~/.local/share/SlayTheSpire2/logs/godot.log`
- Windows：`%APPDATA%\SlayTheSpire2\logs\godot.log`

关键日志行：

- `[Sts2CompatBridge] initialized` — 桥加载成功
- `[Sts2CompatBridge] content-hash addressing enabled. Categories: .. Entries: ..` — 哈希寻址已启用
- `[Sts2CompatBridge] manifest from peer <id>: N characters, M mods, K ext-save entries` — manifest 交换成功
- `[Sts2CompatBridge] content filtering active (peers=N)` — 内容过滤已生效
- `[Sts2CompatBridge] Disabled character CHARACTER.XXX` — 某角色因对方没装对应 mod 被禁用
- `[Sts2CompatBridge] force-join patches applied` — 强制加入好友补丁已应用
- `[Sts2CompatBridge] force-join: showing friend <id> in the Join Friends list` — 列表补上了没有开放大厅的好友
- `[Sts2CompatBridge] force-join: direct P2P connected to host <id>` — 跳过大厅直连成功
- `protocol version mismatch from peer ...` — 两边桥的协议版本不一致，换成同协议版本的 DLL（当前 v3）

如果游戏提示「初始化失败 / mod 初始化异常」，日志里搜 `Exception thrown when calling mod initializer of type Sts2CompatBridge.MainFile`，前面一般是具体的 Harmony patch 异常信息。

## 致谢

- [Alchyr/ModTemplate-StS2](https://github.com/Alchyr/ModTemplate-StS2)：工程模板与模组接入方式参考。
- BaseLib（Alchyr）：运行时兼容的模组扩展框架，桥的存档协调、网络消息与内容过滤都绕不开它。
- 参与跨 mod 联机测试的朋友们，以及所有踩过这些坑的模组作者。

## 免责声明

- 本模组是非官方的第三方工具，与 MegaCrit Games（《杀戮尖塔 2》开发商）及 BaseLib、其他模组的作者无关，也未获其认可或背书。
- 本仓库不包含任何游戏本体文件，也不包含第三方模组的代码或资源；编译时需要你自行拥有正版游戏，并从本机游戏目录引用程序集。
- 本模组通过修改内存中的握手校验、序列化映射与内容过滤，使安装了不同 mod 的玩家能够联机。游戏或相关模组（如 BaseLib 等）更新后，它可能失效、崩溃或导致游戏状态不同步。
- 请在双方知情并同意的前提下，仅用于好友之间的私人联机；请勿用于作弊、破坏他人游戏体验或任何违反游戏服务条款的场景。使用本模组产生的一切后果由使用者自行承担。

## 许可

[MIT](LICENSE)
