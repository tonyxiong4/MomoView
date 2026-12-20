#!/usr/bin/env python3
"""桃映 MomoView XAML 静态校验：命名空间前缀 + 资源键 + 资源内容模型。

背景一：v0.5 App.xaml 用 xmlns:prim=".../presentation/primitives"，
该 URI 在标记扩展字符串 AncestorType=prim:ButtonBase 里解析不出类型，
启动报错。修法是 clr-namespace 形式。

背景二：v0.5.1 IconMore 写成 <PathGeometry> 里装三个 <EllipseGeometry>。
PathGeometry 的内容模型只能是 PathFigure，装几何图形非法。WPF 资源
字典延迟实例化，启动不报错，第一次打开视频创建胶囊、查找 IconMore
时才抛 StaticResourceExtension 异常。键名存在也救不了内容模型错误，
所以本脚本增加内容模型检查，专抓这类延迟实例化才炸的资源。

用法：python3 tests/xaml_check.py [项目根目录]（默认脚本上级目录；
传参用于反向验证：把旧写法写进副本目录应报错退出码 1）。"""
import re, sys, pathlib, xml.etree.ElementTree as ET

ROOT = pathlib.Path(sys.argv[1]).resolve() if len(sys.argv) > 1 \
    else pathlib.Path(__file__).resolve().parent.parent
KNOWN_URIS = {
    "http://schemas.microsoft.com/winfx/2006/xaml/presentation",
    "http://schemas.microsoft.com/winfx/2006/xaml",
    "http://schemas.openxmlformats.org/markup-compatibility/2006",
    "http://schemas.microsoft.com/expression/blend/2008",
}
# Geometry 派生类型（GeometryGroup 的合法子元素）
GEOMETRY_TYPES = {
    "EllipseGeometry", "RectangleGeometry", "LineGeometry", "PathGeometry",
    "GeometryGroup", "CombinedGeometry", "StreamGeometry",
}
# Path 迷你语言命令字母
PATH_COMMANDS = set("MmLlHhVvCcSsQqTtAaZzFf")
errors, warnings = [], []
defined_keys, used_keys = set(), {}


def local(tag):
    """去掉 ET 的 {namespace} 前缀，取本地名。"""
    return tag.rsplit("}", 1)[-1]


def check_content_model(fname, root):
    """资源内容模型审计：延迟实例化资源逐个核对子元素合法性。"""
    counts = {"Geometry": 0, "PathGeometry": 0, "GeometryGroup": 0,
              "Style": 0, "ControlTemplate": 0}
    for el in root.iter():
        name = local(el.tag)
        key = el.get("{http://schemas.microsoft.com/winfx/2006/xaml}Key", "")
        where = f"{fname}: {name}" + (f" x:Key={key}" if key else "")
        children = [local(c.tag) for c in el]

        if name == "Geometry":
            counts["Geometry"] += 1
            text = (el.text or "").strip()
            if not text:
                errors.append(f"{where}: Geometry 文本为空")
            else:
                # 迷你语言粗检：只允许命令字母、数字、符号与空白
                bad = set(re.sub(r"[\d\s.,+\-eE]", "", text)) - PATH_COMMANDS
                if bad:
                    errors.append(f"{where}: Geometry 文本含非法字符 {sorted(bad)}")
                if not any(c in PATH_COMMANDS for c in text):
                    errors.append(f"{where}: Geometry 文本没有路径命令")
            if children:
                errors.append(f"{where}: Geometry 不应有子元素 {children}")

        elif name == "PathGeometry":
            counts["PathGeometry"] += 1
            for c in children:
                if c not in ("PathFigure", "PathGeometry.Figures"):
                    errors.append(
                        f"{where}: PathGeometry 子元素只能是 PathFigure，"
                        f"发现 {c}（多个几何拼图标请用 GeometryGroup）")

        elif name == "GeometryGroup":
            counts["GeometryGroup"] += 1
            if not children:
                errors.append(f"{where}: GeometryGroup 没有子几何")
            for c in children:
                if c not in GEOMETRY_TYPES and c != "GeometryGroup.Children":
                    errors.append(
                        f"{where}: GeometryGroup 子元素必须是 Geometry，"
                        f"发现 {c}")

        elif name == "CombinedGeometry":
            for c in children:
                if c not in ("CombinedGeometry.Geometry1",
                             "CombinedGeometry.Geometry2"):
                    errors.append(f"{where}: CombinedGeometry 非法子元素 {c}")

        elif name == "Style":
            counts["Style"] += 1
            if not el.get("TargetType"):
                errors.append(f"{where}: Style 缺 TargetType")
            for c in el:
                cn = local(c.tag)
                if cn == "Setter" and not c.get("Property"):
                    errors.append(f"{where}: Setter 缺 Property")
                elif cn not in ("Setter", "EventSetter", "Style.Triggers"):
                    errors.append(f"{where}: Style 非法子元素 {cn}")

        elif name == "ControlTemplate":
            counts["ControlTemplate"] += 1
            roots = [c for c in children if c != "ControlTemplate.Triggers"]
            if len(roots) != 1:
                errors.append(
                    f"{where}: ControlTemplate 应有且仅有一个根元素，"
                    f"发现 {roots}")

        elif name in ("Trigger", "DataTrigger", "MultiTrigger"):
            if name == "Trigger" and not el.get("Property"):
                errors.append(f"{where}: Trigger 缺 Property")
            for c in el:
                cn = local(c.tag)
                if cn == "Setter" and not c.get("Property"):
                    errors.append(f"{where}: Trigger 内 Setter 缺 Property")
                elif cn not in ("Setter", "Trigger.EnterActions",
                                "Trigger.ExitActions", "MultiTrigger.Conditions",
                                "DataTrigger.Binding"):
                    errors.append(f"{where}: {name} 非法子元素 {cn}")

        elif name == "Track":
            for c in children:
                if c not in ("Track.DecreaseRepeatButton",
                             "Track.IncreaseRepeatButton", "Track.Thumb"):
                    errors.append(f"{where}: Track 非法子元素 {c}")

    return counts


for xf in sorted(ROOT.glob("*.xaml")):
    text = xf.read_text(encoding="utf-8")
    # 1) XML 良构
    root = None
    try:
        root = ET.fromstring(text)
    except ET.ParseError as e:
        errors.append(f"{xf.name}: XML 不良构 {e}")
    # 2) xmlns 声明
    decls = dict(re.findall(r'xmlns(?::(\w+))?="([^"]+)"', text))
    decls = {k or "": v for k, v in decls.items()}
    for prefix, uri in decls.items():
        if uri not in KNOWN_URIS and not uri.startswith("clr-namespace:"):
            errors.append(f"{xf.name}: 前缀 {prefix or '(默认)'} 映射未知 URI {uri}"
                          "（标记扩展字符串里可能解析不出类型）")
    # 3) 前缀用法：元素名、属性名、标记扩展字符串里的 prefix:Name
    body = re.sub(r'xmlns(?::\w+)?="[^"]+"', "", text)
    body = re.sub(r"<!--.*?-->", "", body, flags=re.S)
    used_prefixes = set(re.findall(r"(?<![\w.-])([A-Za-z_]\w*):[A-Za-z_]", body))
    used_prefixes -= {"http", "https"}  # URI 字面量
    for prefix in sorted(used_prefixes):
        if prefix not in decls:
            errors.append(f"{xf.name}: 使用了未声明前缀 {prefix}:")
        elif decls[prefix] not in KNOWN_URIS and not decls[prefix].startswith("clr-namespace:"):
            errors.append(f"{xf.name}: 前缀 {prefix}: 映射不可解析 {decls[prefix]}")
    print(f"{xf.name}: 声明前缀 {sorted(decls)} 使用前缀 {sorted(used_prefixes)}")
    # 4) 资源键
    defined_keys |= set(re.findall(r'x:Key="([^"]+)"', text))
    for key in re.findall(r"\{(?:Static|Dynamic)Resource\s+([^}\s]+)\}", text):
        used_keys.setdefault(key, []).append(xf.name)
    # 5) 资源内容模型（延迟实例化资源）
    if root is not None:
        counts = check_content_model(xf.name, root)
        print(f"{xf.name}: 内容模型审计 Geometry={counts['Geometry']} "
              f"PathGeometry={counts['PathGeometry']} "
              f"GeometryGroup={counts['GeometryGroup']} "
              f"Style={counts['Style']} "
              f"ControlTemplate={counts['ControlTemplate']}")

# 6) ToolTip 主题样式（v0.8.4 白块根因）：没有全局 ToolTip 样式时
# 用系统默认白底模板，文字被全局 TextBlock 样式刷成纸白，白字白底。
# 要求 App.xaml 有 TargetType=ToolTip 的样式，Background/Foreground
# 都显式设置且不是同一个资源，并带 Template。
tooltip_ok = False
app_xaml = ROOT / "App.xaml"
if app_xaml.exists():
    try:
        app_root = ET.fromstring(app_xaml.read_text(encoding="utf-8"))
    except ET.ParseError:
        app_root = None
    if app_root is not None:
        for el in app_root.iter():
            if local(el.tag) == "Style" and el.get("TargetType") == "ToolTip":
                setters = {c.get("Property"): c.get("Value")
                           for c in el if local(c.tag) == "Setter"}
                bg, fg = setters.get("Background"), setters.get("Foreground")
                if not bg or not fg:
                    errors.append("App.xaml: ToolTip 样式缺 Background/Foreground")
                elif bg == fg:
                    errors.append(f"App.xaml: ToolTip 背景与字色同为 {bg}，会白字白底")
                elif "Template" not in setters:
                    errors.append("App.xaml: ToolTip 样式缺 Template（默认模板白底）")
                else:
                    tooltip_ok = True
                    print(f"ToolTip 样式: Background={bg} Foreground={fg} 带模板")
if not tooltip_ok and not any("ToolTip" in e for e in errors):
    errors.append("App.xaml: 缺全局 ToolTip 样式（悬停提示会白字白底成白块）")

missing = {k: v for k, v in used_keys.items() if k not in defined_keys}
for k, v in sorted(missing.items()):
    errors.append(f"资源键未定义: {k}（用在 {sorted(set(v))}）")
print(f"资源键: 定义 {len(defined_keys)} 个, 引用 {len(used_keys)} 个, 缺失 {len(missing)} 个")
unused = defined_keys - set(used_keys)
if unused:
    print(f"未引用键（仅提示）: {sorted(unused)}")

if errors:
    print("\n校验失败:")
    for e in errors:
        print("  ✗", e)
    sys.exit(1)
print("\nXAML 静态校验通过: 前缀声明/映射正确, 资源键无缺失, 资源内容模型合法")
