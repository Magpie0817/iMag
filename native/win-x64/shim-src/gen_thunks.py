"""为新版 libimobiledevice 系列库生成「导出转发层」（thunk 汇编 + 绑定表 + .def）。

为什么不用 .def 的转发语法（name=模块.name）：
    GNU ld 的 DEF 词法器解析不了带连字符的模块名（libimobiledevice-1.0），
    整份 .def 会报 syntax error；只有 MSVC 的 link.exe 支持这种跨模块转发。

所以改成「汇编 thunk + 加载时绑定」：
    - 每个导出一条 jmp *slot(%rip)，x64 下参数原样透传，对调用方完全透明；
    - slot 由 <模块>_slot.c 里的构造函数用 GetProcAddress 填好；
    - 真实库通过导入库成为本 DLL 的静态依赖，OS 会在跑我们的 DllMain 之前
      就把它加载好，所以构造函数里只需要 GetModuleHandleA（不碰加载器锁）。

用法：
    python gen_thunks.py <真实库.dll> <输出目录> <模块名> <宿主模块名> [自己实现的导出名...]
输出：
    <输出目录>/<模块名>_thunk.S
    <输出目录>/<模块名>_slot.c
    <输出目录>/<模块名>.def
"""
import os
import sys

from pexp import pe_exports

S_HEADER = """/* 由 gen_thunks.py 生成，请勿手改。
 * 源库：%s
 * 每个导出一条 jmp，目标地址在 DLL 加载时由 %s_slot.c 的构造函数填好。 */

    .text
"""

S_THUNK = """
    .p2align 4
    .globl %(name)s
%(name)s:
    jmp *slot_%(name)s(%%rip)
"""

S_SLOT = """
    .p2align 3
    .globl slot_%(name)s
slot_%(name)s:
    .quad 0
"""

C_HEADER = """/* 由 gen_thunks.py 生成，请勿手改。
 * 源库：%(src)s
 *
 * shim_bind() 在 DLL 加载时（CRT 初始化）把每条 thunk 的 slot 指向真实库里的函数。
 * 真实库是本 DLL 的静态导入依赖（见 shim_anchor），所以此处它一定已经加载，
 * 这里只用 GetModuleHandleA —— 不在 DllMain 里触发加载器。 */
#include <windows.h>
#include <stddef.h>

extern void *__imp_%(anchor)s;

/* 只为在导入表里留下一条指向真实库的记录，值本身不用 */
void *shim_anchor = (void *)&__imp_%(anchor)s;

"""

C_TABLE_HEAD = """typedef struct { void *volatile *slot; const char *name; } shim_entry;

"""

C_BIND = """
__attribute__((constructor))
static void shim_bind(void)
{
    HMODULE real = GetModuleHandleA("%(host)s");
    if (real == NULL) real = LoadLibraryA("%(host)s");   /* 理论上走不到，兜底 */
    if (real == NULL) return;                            /* 绑定失败 -> 调用时才会暴露 */

    for (size_t i = 0; i < sizeof(g_entries) / sizeof(g_entries[0]); ++i)
        *g_entries[i].slot = (void *)GetProcAddress(real, g_entries[i].name);
}
"""


def main():
    src, outdir, module, host = sys.argv[1], sys.argv[2], sys.argv[3], sys.argv[4]
    own = set(sys.argv[5:])

    exports = [n for n in pe_exports(src) if n not in own]
    if not exports:
        raise SystemExit("没有可转发的导出，检查源库：" + src)
    os.makedirs(outdir, exist_ok=True)

    with open(os.path.join(outdir, module + "_thunk.S"), "w", encoding="utf-8", newline="\n") as f:
        f.write(S_HEADER % (os.path.basename(src), module))
        # 先把所有代码写完（全程 .text），再切到 .data 放槽位；
        # 之前把两段写在一个模板里，第二个 thunk 起就全落进 .data，调用直接 AV
        for name in exports:
            f.write(S_THUNK % {"name": name})
        f.write("\n    .data\n")
        for name in exports:
            f.write(S_SLOT % {"name": name})

    with open(os.path.join(outdir, module + "_slot.c"), "w", encoding="utf-8", newline="\n") as f:
        f.write(C_HEADER % {"src": os.path.basename(src), "anchor": exports[0]})
        f.write(C_TABLE_HEAD)
        f.write("extern void *" + ", *".join("slot_" + n for n in exports) + ";\n\n")
        f.write("static const shim_entry g_entries[] = {\n")
        for name in exports:
            f.write('    { &slot_%s, "%s" },\n' % (name, name))
        f.write("};\n")
        f.write(C_BIND % {"host": host})

    with open(os.path.join(outdir, module + ".def"), "w", encoding="utf-8", newline="\n") as f:
        f.write("LIBRARY %s\nEXPORTS\n" % module)
        for name in exports:
            f.write("    %s\n" % name)
        for name in sorted(own):
            f.write("    %s\n" % name)

    # 给 dlltool 造导入库用：只列真实库自己的导出，不带我们补的那些
    with open(os.path.join(outdir, module + "_real.def"), "w", encoding="utf-8", newline="\n") as f:
        f.write("EXPORTS\n")   # dlltool 用 --dllname 指定真实 DLL 名，这里不能写带连字符的 LIBRARY
        for name in pe_exports(src):
            f.write("    %s\n" % name)

    print("%-14s thunk %3d 个 + 自带实现 %d 个" % (module, len(exports), len(own)))


if __name__ == "__main__":
    main()
