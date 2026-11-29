# 出问题了

## 游戏起不来
先看右下角提示，再打开版本设置 → 日志文件夹里的 `latest.log`；
开了 AI 分析的话，「AI 分析」页会有一份中文报告。

## 启动器打不开
删掉 `CMC/logs` 里最近的日志再试；仍然不行就把日志发到
[GitHub Issues](https://github.com/yellowanchor/cmc-launcher/issues)。

## 皮肤不显示
离线皮肤走资源包 + CustomSkinLoader：装成资源包后要在「选项 → 资源包」
里确认 `CMC-<玩家名>` 在右侧；装了 CustomSkinLoader 的整合包会额外写
`CustomSkinLoader/LocalSkin/skins/<玩家名>.png`。
