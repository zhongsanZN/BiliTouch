# 崩坏：星穹铁道

背景与角色素材取自 B 站官方静态主题套装原包（Suit `53592`）的逐字节副本，无 AI 重绘。

- 获取日期：2026-11-30
- 套装 ID：53592（静态主题 ID：53589）
- 官方页面：https://www.bilibili.com/h5/mall/suit/detail?navhide=1&id=53592
- 原包：https://i0.hdslb.com/bfs/garb/zip/f7a7c75fce264b146a240d0125ac9db34859de24.zip
- 原包 MD5（下载后核验一致）：8e8e07b8b36f7e48917f310f61bb7a39
- 元数据：https://api.bilibili.com/x/garb/v2/mall/suit/detail?item_id=53592
- 同套装互动原图：`reaction_like_on.png`（套装 `thumbup` 点赞预览原图）、`reaction_favorite_on.png`（套装 `play_icon` 静态图标原图）、`reaction_coin_off.png` 与 `reaction_coin_on.png`（套装表情原图「震惊」「打招呼」）。

桌面适配由 `Helpers/SkinSurface.cs` 与 `Helpers/SkinService.cs` 以 WPF 绘制：左侧淡入原 `head_bg.jpg` 星穹列车天球仪原画，右侧对 `tail_bg.png` 的纯星夜流星区域固定尺寸镜像平铺，整体自左向右柔和过渡，不改写原图字节。

操作语义道具图标取自游戏原始资源（`Mar-7th/StarRailRes`）：
- 投币（1 枚）：`action_coin.png` — **巡镝**（`icon/item/120002.png`，用户指定）
- 投币（2 枚）：`action_coins.png` — **双巡镝**（两枚原始 `120002.png` 扇形叠放排版，未重绘像素）
- 点赞：`action_like.png` — **崇高道德的赞许**（`icon/item/140005.png`）
- 收藏：`action_favorite.png` — **古老梦华**（`icon/item/3.png`）
- 分区入口：`action_puzzle.png` — **星轨专票**（`icon/item/102.png`）

互动角色映射：点赞为三月七笑颜 → 三月七点赞；投出巡镝为帕姆震惊 → 帕姆星光挥手；收藏为三月七探头 → 三月七星星眼。

美术权利归 miHoYo / HoYoverse 及哔哩哔哩相应权利人所有，未查得独立再分发授权，不能视为项目代码 GPL 许可的一部分。主题资源与游戏图标不因随软件分发而改为 GPL；使用者须尊重原权利人的独立权利。
