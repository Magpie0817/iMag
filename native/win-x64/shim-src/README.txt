导出转发层源码（imobiledevice.dll / plist.dll / usbmuxd.dll）
============================================================

这三个 DLL 不是「编译出来的库」，而是一层薄薄的**导出转发层**：
托管层（iMobileDevice-net 1.3.17）按短名 DllImport（imobiledevice / plist / usbmuxd），
而自编译产物叫 libimobiledevice-1.0.dll / libplist-2.0.dll / libusbmuxd-2.0.dll，
名字对不上，所以中间加一层同名的 DLL 把调用接过去。

一、为什么不直接把文件改个名
------------------------------------------------------------
改名能解决「名字」，但解决不了「托管层要的符号新库里没有」。
实测（对着 1.4.0-9-gfa0f791 + libplist 2.7.0）：

  imobiledevice: 托管层声明 296 个入口点，新库缺 8 个
      pinvoke_get_string_length / pinvoke_free_string   <- fork 私有的字符串封送辅助
      idevice_set/get_socket_type、idevice_set/get_tcp_endpoint、
      idevice_set_debug_callback、screenshotr_screenshot_free
  plist:        托管层声明 76 个，新库缺 3 个
      plist_dict_insert_item、plist_to_xml_free、plist_to_bin_free
  usbmuxd:      托管层声明 24 个，新库缺 4 个（4 个 socket_type / tcp_endpoint）

本层 = 332/105/21 条转发 + 上面 15 个自己实现的符号。

二、文件
------------------------------------------------------------
  gen_thunks.py     生成器：读真实库的导出表 -> 输出 thunk 汇编 + 绑定表 + .def
  pexp.py           gen_thunks.py 依赖的 PE 导出表解析
  *_shim.c          手写：那 15 个「新库没有」的符号
  *_thunk.S         生成：每个导出一条 jmp *slot(%rip)
  *_slot.c          生成：DLL 加载时用 GetProcAddress 把 slot 填成真实函数地址
  *.def             生成：导出名清单（纯名字，不带跨模块转发）
  build.sh          一键重建，产物直接写回上一层目录

*_thunk.S / *_slot.c / *.def 是生成物，留着只是为了方便 review；
真正 rebuild 请跑 build.sh（会重新生成一遍）。

三、为什么不用 .def 的转发语法（name=模块.name）
------------------------------------------------------------
MSVC 的 link.exe 支持跨模块转发，GNU ld 不支持带连字符的模块名：
写 `afc_client_free=libimobiledevice-1.0.afc_client_free` 会让整份 .def 报
"syntax error"（词法器把 - 和第二个 . 吃掉了）。本机没有 lld-link，所以改用
「汇编 thunk + 加载时绑定」这套等价方案：x64 调用约定下参数原样透传，开销只有一条 jmp。

四、几个踩过的坑（改代码前先看）
------------------------------------------------------------
1) thunk 和 slot 必须分两段写（全 .text 写完再切 .data）。
   早先一个模板里混着写，从第二个 thunk 起全落进 .data，调用直接 AccessViolation。
2) 绑定函数必须带 __attribute__((constructor))。漏掉就不会执行，
   slot 全是 0，第一次调用 jmp *0 崩。
3) 真实库要做成静态导入依赖（build.sh 里把 DLL 直接喂给 ld）。
   这样 OS 会先加载它，构造函数里只需要 GetModuleHandleA，不在 DllMain 里碰加载器锁。
4) plist_dict_insert_item 不能实现成「set + plist_free」。
   libplist 2.x 的 plist_dict_set_item 是接管所有权（不额外 retain），
   再 free 会把已挂进 dict 的节点释放掉，dict 里只剩 key，
   随后 plist_to_xml 直接 assert（xplist.c: (count % 2) == 0，实测复现）。
5) 目标路径含中文时 gcc/ld 找不到文件 —— build.sh 因此在 %TEMP% 下编译。

五、重建
------------------------------------------------------------
  sh native/win-x64/shim-src/build.sh

前置：MSYS2 mingw64（C:/msys64/mingw64/bin，可用 GCC_DIR 覆盖）+ Python 3。
产物：native/win-x64/{imobiledevice,plist,usbmuxd}.dll

六、怎么确认生效
------------------------------------------------------------
应用「开发者选项 → 查看原始诊断输出」里的 [原生] 行会打印：
  imobiledevice.dll 已加载：<路径>（大小，时间）
认大小最直接：本层 imobiledevice.dll = 93,416 字节，NuGet 旧版 = 184,320 字节（约一半）；
plist.dll 43,645 / 64,512；usbmuxd.dll 28,804 / 40,448。
