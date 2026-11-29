# LTEXP

LTEXP 是从 [LTOG](https://github.com/rlaphoenix/LTOG) 派生的 Windows 磁带归档与恢复应用。桌面程序通过无挂载辅助进程访问 LTFS，使用独立的安装标识、数据目录和文件格式版本。开发范围与真机验收项见 [PLAN.md](PLAN.md)。

## 下载

Windows x64 预览版安装包见 [LTEXP Releases](https://github.com/ncswwxb74/LTEXP/releases)。下载 Assets 中的 `LTEXP-版本号-setup.exe`，安装后从开始菜单打开 LTEXP。

## 构建

在 Windows x64 上使用 .NET 8 SDK 和 PowerShell。

~~~powershell
.\build.ps1 -Test
~~~

构建产物放在 artifacts 下的新目录。运行 LTEXP.exe 打开桌面应用，运行 LTEXP.Archive.exe --help 查看命令。使用 -Installer 可通过 Inno Setup 6 生成独立安装包。磁带读取引擎从固定版本的 WinLtfs 源码构建，构建入口在 [native/headless](native/headless)。将读取引擎输出目录传给 -NativeDirectory，构建脚本会将它放入发行目录的 headless 子目录。

## 试用目录卷

以下例子用一个空目录模拟一盘磁带。源目录、本地历史库、卷目录和恢复目标使用各自独立的位置。先预览，再写入。运行成功后，程序输出本批次 manifest.json 的路径。

~~~powershell
.\LTEXP.Archive.exe plan --source D:\Photos --history C:\LTEXP-History --mode full --layout tar --strict
.\LTEXP.Archive.exe backup --source D:\Photos --history C:\LTEXP-History --mode full --layout tar --volume-dir E:\VolumeA --strict
~~~

完整、增量和差异模式可搭配 tar 或 loose 布局。多次提供 --volume-dir 可选择多个卷。清单记录各版本实际所在的卷。使用 restore 的 --select 可挑选目录或单个文件。将完成卷带到新机器后，使用 import 重建本地历史记录。SHA-256 内容比对与磁带索引提交分别记录。备份保留源文件。

## 组件与来源

- [桌面应用](desktop/README.md) 提供离线索引浏览和作业队列。
- [备份规划](archive/Planning/README.md) 定义基准选择、版本、卷依赖和提交凭据。
- [归档写入](archive/Writing/README.md) 实现流式 PAX TAR、散文件及断点核对。
- [带序恢复](archive/Restore/README.md) 解析卷标签与分段，规划 64 位范围读取并校验结果。
- [源文件扫描](archive/Sources/README.md) 处理 NTFS 时间、备用流、硬链接和重解析点。

保留的 src 目录为原 LTOG 源代码。LTEXP 的构建入口使用 desktop 和 archive。版权和第三方组件见 [LICENSE](LICENSE) 及 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
