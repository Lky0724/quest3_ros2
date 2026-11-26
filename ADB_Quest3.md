# Quest 3 ADB 常用命令

> 前提：头显已开启开发者模式，USB 连接电脑后在头显里点「允许 USB 调试」。
> 本项目包名：`com.DefaultCompany.VRTemplate`

## 0. 检查连接

```bash
adb devices                 # 应显示设备序列号 + "device"（若是 unauthorized，戴上头显点允许）
```

可选：无线 ADB（先用 USB 连一次）

```bash
adb shell ip route          # 查头显 IP（src 后面那个）
adb tcpip 5555
adb connect <头显IP>:5555   # 之后可拔掉 USB
```

## 1. 推送并安装 APK

### 方式 A：直接安装（推荐）

```bash
adb install -r Quest3-ROS2-garmi-head-test-fps-overlay2.apk
```

- `-r`：覆盖安装（保留数据）
- `-d`：允许降级安装（版本号更低时）
- `-g`：自动授予所有运行时权限

如果提示签名不一致 (`INSTALL_FAILED_UPDATE_INCOMPATIBLE`)，先卸载再装：

```bash
adb uninstall com.DefaultCompany.VRTemplate
adb install Quest3-ROS2-garmi-head-test-fps-overlay2.apk
```

### 方式 B：先 push 再在设备上安装

```bash
adb push Quest3-ROS2-garmi-head-test-fps-overlay2.apk /data/local/tmp/app.apk
adb shell pm install -r /data/local/tmp/app.apk
adb shell rm /data/local/tmp/app.apk
```

### 启动 / 停止 / 查看日志

```bash
adb shell monkey -p com.DefaultCompany.VRTemplate -c android.intent.category.LAUNCHER 1   # 启动
adb shell am force-stop com.DefaultCompany.VRTemplate                                    # 停止
adb logcat -s Unity                                                                      # 只看 Unity 日志
adb shell pm list packages | grep -i vrtemplate                                          # 确认已安装
```

安装后在头显里：应用库 → 右上角筛选 →「未知来源」中找到应用。

## 2. 导出头显录屏视频到本地

头显录屏（Meta 按钮 + 扳机，或快捷菜单里的「录制视频」）默认保存在：

```
/sdcard/Oculus/VideoShots/
```

截图在 `/sdcard/Oculus/Screenshots/`。

```bash
adb shell ls -lt /sdcard/Oculus/VideoShots/                     # 列出视频（最新在前）

adb pull /sdcard/Oculus/VideoShots/<文件名>.mp4 ./               # 导出单个视频
adb pull /sdcard/Oculus/VideoShots/ ./VideoShots/               # 导出整个文件夹
adb pull /sdcard/Oculus/Screenshots/ ./Screenshots/             # 导出截图
```

只导出最新一个视频：

```bash
adb pull "/sdcard/Oculus/VideoShots/$(adb shell ls -t /sdcard/Oculus/VideoShots/ | head -n1 | tr -d '\r')" ./
```

导出后清理头显空间（可选）：

```bash
adb shell rm /sdcard/Oculus/VideoShots/<文件名>.mp4
```

### 用 ADB 直接录屏（替代方案）

```bash
adb shell screenrecord --time-limit 60 /sdcard/rec.mp4   # 最长 180 秒，Ctrl+C 结束
adb pull /sdcard/rec.mp4 ./
```

> 注意：`screenrecord` 录到的是双眼原始画面，可能带畸变；头显自带录制的是单眼校正后的画面，一般更适合演示。

## 3. 多设备时

```bash
adb -s <序列号> install -r xxx.apk
adb -s <序列号> pull /sdcard/Oculus/VideoShots/ ./
```
