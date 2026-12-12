#!/usr/bin/env bash
# 接收区自由选择（逐字选中）离屏自检：编译并运行（不启动主程序）
# 用法：bash tests/SelectionSim/run.sh
#
# 注意：MSYS 不会转换带冒号的参数（-r:/c/... 会被原样传给 csc，导致找不到元数据文件），
# 因此这里所有路径都用 Windows 风格（C:/...、D:/...）。
set -uo pipefail

here="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
repo="$(cd "$here/../.." && pwd)"
out_win="$(cygpath -m "$here/bin")"
prog_win="$(cygpath -m "$here/Program.cs")"
line_win="$(cygpath -m "$repo/UI/ReceiveLine.cs")"
hl_win="$(cygpath -m "$repo/UI/HighlightTextBlock.cs")"
sel_win="$(cygpath -m "$repo/UI/ReceiveSelection.cs")"

csc="D:/Microsoft Visual Studio/18/Community/MSBuild/Current/Bin/Roslyn/csc.exe"
ref="C:/Program Files (x86)/Reference Assemblies/Microsoft/Framework/.NETFramework/v4.8"

if [ ! -x "/d/Microsoft Visual Studio/18/Community/MSBuild/Current/Bin/Roslyn/csc.exe" ]; then
  echo "找不到 csc：$csc" >&2
  exit 2
fi

mkdir -p "$here/bin"

"$csc" -nologo -nostdlib+ -target:exe -platform:anycpu -langversion:latest \
  -out:"$out_win/SelectionSim.exe" \
  -r:"$ref/mscorlib.dll" \
  -r:"$ref/System.dll" \
  -r:"$ref/System.Core.dll" \
  -r:"$ref/WindowsBase.dll" \
  -r:"$ref/PresentationCore.dll" \
  -r:"$ref/PresentationFramework.dll" \
  -r:"$ref/System.Xaml.dll" \
  "$prog_win" \
  "$line_win" \
  "$hl_win" \
  "$sel_win" || exit 3

"$here/bin/SelectionSim.exe"
exit $?
