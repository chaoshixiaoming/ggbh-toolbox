# -*- coding: utf-8 -*-
"""
从游戏配置参考里抽出「道具全名索引」，输出成 JS 数据片段，供控制台页面内联。
用法：
    python gen_catalog.py <配置目录> <输出 js>

输出内容形如：window.CATALOG=[{"id":3011011,"n":"石沉戒","t":"装备","l":"1"}, ...];
"""
import json
import os
import sys


def load(base, name):
    with open(os.path.join(base, name), encoding="utf-8") as f:
        return json.load(f)


def main():
    base = sys.argv[1]
    out = sys.argv[2]

    props = load(base, "ItemProps.json")
    types = load(base, "ItemType.json")
    loc = load(base, "LocalText.json")

    text = {}
    for r in loc:
        k = r.get("key")
        if k is not None:
            text[str(k)] = r.get("ch") or ""

    type_name = {}
    for r in types:
        tid = str(r.get("id"))
        nm = text.get(str(r.get("name")), str(r.get("name")))
        if nm and nm != "0":
            type_name[tid] = nm

    items = []
    for r in props:
        iid = str(r.get("id"))
        nm = text.get(str(r.get("name")), "")
        if not nm or nm == "0":
            continue
        items.append({
            "id": int(iid) if iid.isdigit() else iid,
            "n": nm,
            "t": type_name.get(str(r.get("type")), "其他"),
            "l": r.get("level", "0"),
        })

    items.sort(key=lambda x: str(x["n"]))

    payload = "window.CATALOG=" + json.dumps(items, ensure_ascii=False, separators=(",", ":")) + ";"

    with open(out, "w", encoding="utf-8") as f:
        f.write(payload)

    print("items=%d -> %s (%d bytes)" % (len(items), out, os.path.getsize(out)))


if __name__ == "__main__":
    main()
