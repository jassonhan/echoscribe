"""从 NVIDIA cuDNN redistributable zip 里只取需要的 DLL（HTTP Range + zip 中央目录）。

用法:
  python scripts/fetch-cudnn-dll.py <zip-url> <out-dir> <文件名关键字> [更多关键字...]

为什么：cuDNN Windows cuda13 包 326 MiB，而 ONNX Runtime CUDA EP 只需要 bin/ 下几个 DLL。
服务器支持 Range 时，只下载这些条目的压缩数据即可，省掉整包传输。
"""
import os
import struct
import sys
import urllib.request
import zlib

URL = sys.argv[1]
OUT = sys.argv[2]
WANT = sys.argv[3:]


def total_size():
    req = urllib.request.Request(URL, method="HEAD")
    with urllib.request.urlopen(req, timeout=60) as r:
        return int(r.headers["Content-Length"])


def fetch(start, end):
    req = urllib.request.Request(URL, headers={"Range": f"bytes={start}-{end}"})
    with urllib.request.urlopen(req, timeout=120) as r:
        if r.status not in (200, 206):
            raise RuntimeError(f"Range 请求失败 HTTP {r.status}")
        return r.read()


def find_eocd(size):
    tail_len = min(size, 65557)
    tail = fetch(size - tail_len, size - 1)
    pos = tail.rfind(b"PK\x05\x06")
    if pos < 0:
        raise RuntimeError("找不到 zip EOCD（服务器可能不支持 Range）")
    e = struct.unpack_from("<4s4H2LH", tail, pos)
    # sig, disk, cd_disk, n_this, n_total, cd_size, cd_offset, comment_len
    cd_size, cd_offset = e[5], e[6]
    return cd_offset, cd_size


def main():
    os.makedirs(OUT, exist_ok=True)
    size = total_size()
    print(f"zip size = {size/1048576:.1f} MiB")
    cd_off, cd_size = find_eocd(size)
    print(f"central directory at {cd_off}, {cd_size} bytes")
    cd = fetch(cd_off, cd_off + cd_size - 1)

    p = 0
    extracted = []
    listing = len(WANT) == 1 and WANT[0] == "--list"
    while p + 46 <= len(cd) and cd[p:p + 4] == b"PK\x01\x02":
        (_, _, _, flags, method, _, _, crc, comp_size, raw_size,
         name_len, extra_len, comment_len, _, _, _, local_off) = struct.unpack_from(
            "<4s6H3L5H2L", cd, p)
        name = cd[p + 46:p + 46 + name_len].decode("utf-8", "replace")
        p += 46 + name_len + extra_len + comment_len
        base = os.path.basename(name).lower()
        if listing:
            if base.endswith(".dll"):
                print(f"  {raw_size/1048576:8.1f} MiB  {name}")
            continue
        if not any(w.lower() in base for w in WANT):
            continue
        # local header 里有真正的数据偏移
        lh = fetch(local_off, local_off + 29)
        if lh[:4] != b"PK\x03\x04":
            print("  跳过（local header 无效）", name)
            continue
        l_name_len, l_extra_len = struct.unpack_from("<HH", lh, 26)
        data_off = local_off + 30 + l_name_len + l_extra_len
        data = fetch(data_off, data_off + comp_size - 1)
        if method == 8:
            data = zlib.decompress(data, -15)
        elif method != 0:
            print("  跳过（压缩方法", method, "）", name)
            continue
        dst = os.path.join(OUT, os.path.basename(name))
        with open(dst, "wb") as f:
            f.write(data)
        extracted.append((os.path.basename(name), len(data)))
        print(f"  + {os.path.basename(name)} {len(data)/1048576:.1f} MiB")

    if not extracted:
        raise RuntimeError("没有匹配到任何 DLL；用 zipinfo 检查文件名")
    print("完成：", ", ".join(n for n, _ in extracted))


if __name__ == "__main__":
    main()
