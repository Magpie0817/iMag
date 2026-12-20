自编译原生库 + 导出转发层
============================================================

本目录就是「换库」的落地位置：把自编译的 DLL 放进来，重新编译工程就会用它们，
取代 NuGet 包（imobiledevice-net 1.3.17）里的旧版。目录清空或删掉，构建自动退回旧版。

当前内容（只有本层的 *.dll 会被打进安装包，共 9 个 / 约 8.4 MB）：
  libimobiledevice-1.0.dll   1.4.0-9-gfa0f791（自编译，MSYS2 mingw64）
  libplist-2.0.dll           2.7.0
  libusbmuxd-2.0.dll         2.1.0
  libimobiledevice-glue-1.0.dll / libcrypto-3-x64.dll / libssl-3-x64.dll
  imobiledevice.dll  ┐
  plist.dll          ├─ 本工程自带的「导出转发层」，源码见 shim-src/
  usbmuxd.dll        ┘

这 9 个是「应用运行」的完整闭环：把它们的导入表逐层展开，剩下的依赖全是系统库
（KERNEL32 / ADVAPI32 / CRYPT32 / WS2_32 / OLE32 / SHELL32 / IPHLPAPI / MSVCRT），
所以目标机器**不需要**预装 MSYS2、也不需要 VC++ 运行库。

自 1.0.9.21 起，恢复 / DFU 检测、退出恢复模式也直接通过 irecovery.dll（libirecovery）
在进程内完成，不再启动根目录的 irecovery.exe；根目录的 irecovery.exe / readline.dll
已从安装包剔除（Tools\ramdisk\ir\ 下的那套是 PwnDFU / ramdisk 专用，保持不动）。
工程还会过滤掉 NuGet 附带但应用没有调用的 idevice*.exe 及其旧依赖（OpenSSL 1.1、
libxml2、libusb0、pcre/iconv/lzma 等，见 iMag.csproj 的 DropUnusedBundledFiles）。
根目录只保留确有调用点的 idevicerestore / idevicesyslog，以及应用自己 P/Invoke 的
irecovery.dll、libusb 等运行库。以后新增命令行工具调用时，记得同步那份过滤清单，
否则该工具会被构建阶段排除。

tools/ 子目录（47 个文件 / 约 20 MB，**不会**被打包）：
  22 个 idevice*.exe、syscfg.xml、以及只有这些 exe 才用到的 24 个 DLL
  （libcurl / libssh2 / libnghttp* / libidn2 / libunistring / libintl / iconv /
    libbz2 / liblzma / libzstd / libzip / brotli / libstdc++ / libgcc / libwinpthread / zlib1 / libtatsu）。
  应用本身从不 shell out 调这些 exe，留着只是方便手工排查（比如 idevice_id -l 看设备）。
  需要它们随包发布时再挪回上层即可，但没必要。

一、为什么需要中间那三个转发层
------------------------------------------------------------
托管层按短名 DllImport：imobiledevice / plist / usbmuxd。自编译产物是 lib*-1.0.dll
这种名字，直接放进来根本不会被加载；而光改名也不够 —— 新库还缺 15 个托管层要用的符号
（fork 私有的 pinvoke_* 字符串封送辅助、旧版 socket_type/tcp_endpoint 开关、
plist 1.x 的三个 *_free / insert API）。

所以 imobiledevice.dll / plist.dll / usbmuxd.dll 是一层「同名的转发壳」：
332/105/21 个导出各一条 jmp 转给真实库，另外自己实现那 15 个。
细节与踩坑记录见 shim-src/README.txt；重建用 shim-src/build.sh。

二、怎么确认真的换上了
------------------------------------------------------------
1) 编译输出会打印：
     使用自编译原生库，已排除 NuGet 同名副本：imobiledevice.dll, plist.dll, usbmuxd.dll
2) 运行后看「开发者选项 → 查看原始诊断输出」的 [原生] 行：会列出每个 DLL
   实际加载的完整路径 / 大小 / 修改时间。认大小最直接：
     转发壳 imobiledevice.dll = 93,416 字节；NuGet 旧版 = 184,320 字节（约一半）
     plist.dll 43,645 / 64,512；usbmuxd.dll 28,804 / 40,448
   同样的内容也会写进 %LOCALAPPDATA%\iMag\diag.log。
3) 打包成 MSIX 后，把 .msix 改名成 .zip 解开，看根目录里这几个文件的大小/时间戳。

三、回退
------------------------------------------------------------
删掉本目录下的 *.dll（或整个 native\win-x64 目录），重新编译 —— NuGet 的旧版会重新进来，
行为与没做这次替换前一致。构建脚本按「目录存在与否」判断，不会残留半套文件。

四、换到别的机器上会怎样
------------------------------------------------------------
终端用户（装包的人）：什么都不用做。9 个 DLL 是作为 Content 打进 MSIX 的，落在包根目录，
和 exe 同级；依赖全是系统库，不需要预装 MSYS2 / VC++ 运行库。约 +8.4 MB（未压缩）。
唯一要求：包必须是 x64（这些 DLL 是 x64 的）。哪天要出 ARM64，得用 ARM64 工具链重编一套。

参与编译的人：源码里必须带本目录这 9 个 *.dll —— 它们是二进制，一旦被 .gitignore 之类
吞掉，构建会**静默回退**到 NuGet 旧版（不报错，只是白换），届时就靠第二节的 [原生] 日志
（93,416 字节 vs 184,320 字节）来发现。只想编译的话不需要 gcc / python；
只有在要重建转发壳时，才需要 MSYS2 mingw64 + Python 3（见 shim-src/build.sh）。

五、ABI 风险（换库后务必回归这几条）
------------------------------------------------------------
iMobileDevice-net 1.3.17 的托管封装是按某个具体版本的 C 头文件生成的。换新版原生库后重点回归：
  - 设备识别 / 配对（idevice_get_device_list、lockdownd）
  - 应用列表 + 体积（instproxy_browse + ReturnAttributes）
  - 应用卸载（instproxy_uninstall）
  - AFC 读文件（图标提取）
  - 验机 / 基带（diagnostics_relay）
以上任一路径出现 0xC0000374（堆损坏）或 AccessViolation，说明函数签名/结构体对不上，
要么重编托管封装，要么按第三节回退。

注：应用「占用空间」显示不出来**不是**旧库导致的 —— 根因是 instproxy_browse 没传
ReturnAttributes，包内旧版原生库也能正确返回体积（真机实测 13/13 应用、7.77GB）。
换库只是为了新 iOS 支持，不是修那个 bug 的必需项。
