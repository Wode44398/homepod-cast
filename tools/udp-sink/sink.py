"""探针 Q23 的电脑侧收包器：数丢包、量到达抖动。

手机端按 352 帧 @44100Hz = 7.9819 ms 一包地发 1444 字节 UDP，
包体前 4 字节是大端序号。这边只管收、数、算。

    python tools/udp-sink/sink.py            # 听 0.0.0.0:6002
    python tools/udp-sink/sink.py --port 6002 --report 30
    python tools/udp-sink/sink.py --duration 960     # 收 16 分钟后自动出报告

手机上填的目标地址就是本机的局域网 IP（脚本启动时会打出来）。
"""
import argparse
import socket
import statistics
import sys
import time

PKT = 1444
PERIOD_MS = 352 / 44100 * 1000  # 7.9819


def local_ips():
    ips = []
    try:
        for info in socket.getaddrinfo(socket.gethostname(), None, socket.AF_INET):
            ip = info[4][0]
            if ip not in ips and not ip.startswith("127."):
                ips.append(ip)
    except OSError:
        pass
    return ips


def main():
    ap = argparse.ArgumentParser()
    ap.add_argument("--port", type=int, default=6002)
    ap.add_argument("--report", type=float, default=30.0, help="每隔几秒打一次小结")
    ap.add_argument("--duration", type=float, default=0.0,
                    help="收满这么多秒就自己结束并出报告（0=一直收）。"
                         "Windows 上 Ctrl+C 有时传不进来，跑长测试建议用这个")
    a = ap.parse_args()

    s = socket.socket(socket.AF_INET, socket.SOCK_DGRAM)
    s.setsockopt(socket.SOL_SOCKET, socket.SO_RCVBUF, 4 << 20)
    s.bind(("0.0.0.0", a.port))
    s.settimeout(1.0)

    print(f"听 0.0.0.0:{a.port}，手机上填这些地址之一：")
    for ip in local_ips():
        print(f"    {ip}:{a.port}")
    print("等第一个包… (Ctrl+C 结束并出总报告)\n", flush=True)

    first_seq = None
    last_seq = None
    got = 0
    dupes = 0
    reorder = 0
    lost_total = 0
    gaps = []                 # (缺口起始seq, 连续丢几个)
    arrivals = []             # 相邻到达间隔 ms
    t_prev = None
    t_start = None
    t_report = None
    max_gap_ms = 0.0

    try:
        while True:
            try:
                data, _ = s.recvfrom(2048)
            except socket.timeout:
                if t_start is not None:
                    # 注意：这里【不】更新 max_gap_ms。收不到包可能只是发包方已经停了，
                    # 把尾巴上的空等算成「冻结」会造出一个看着像结论的假数字。
                    # 真正的冻结必须由「后面又收到了包」来封口，那由下面的到达间隔统计负责。
                    live_stall = (time.monotonic() - t_prev) * 1000
                    if live_stall > 2000:
                        print(f"    …已 {live_stall / 1000:.0f}s 没收到包"
                              f"（发包方停了？还是被冻住了？收到下一个包才知道）", flush=True)
                    if a.duration and time.monotonic() - t_start >= a.duration:
                        break
                continue

            now = time.monotonic()
            if len(data) < 4:
                continue
            seq = int.from_bytes(data[:4], "big")

            if first_seq is None:
                first_seq, t_start, t_report = seq, now, now
                print(f"首包 seq={seq} size={len(data)}B", flush=True)
            else:
                d = seq - last_seq
                if d == 1:
                    pass
                elif d > 1:
                    lost_total += d - 1
                    gaps.append((last_seq + 1, d - 1))
                elif d == 0:
                    dupes += 1
                else:
                    reorder += 1
                dt = (now - t_prev) * 1000
                arrivals.append(dt)
                max_gap_ms = max(max_gap_ms, dt)

            got += 1
            last_seq = max(seq, last_seq) if last_seq is not None else seq
            t_prev = now

            if now - t_report >= a.report:
                span = seq - first_seq + 1
                print(f"[{now - t_start:6.0f}s] 收 {got}  期望 {span}  "
                      f"丢 {lost_total} ({lost_total / max(span, 1) * 100:.3f}%)  "
                      f"最大间隔 {max_gap_ms:.0f}ms", flush=True)
                t_report = now

            if a.duration and now - t_start >= a.duration:
                break
    except KeyboardInterrupt:
        pass

    print("\n================ 总报告 ================")
    if first_seq is None:
        print("一个包都没收到。检查：手机和电脑同网段？防火墙放行 UDP 这个端口了吗？")
        return 1
    span = last_seq - first_seq + 1
    dur = t_prev - t_start
    print(f"时长            {dur:.1f} s")
    print(f"序号范围        {first_seq} … {last_seq}  (期望 {span} 包)")
    print(f"实收            {got}")
    print(f"丢失            {lost_total}  ({lost_total / max(span, 1) * 100:.4f}%)")
    print(f"重复 / 乱序     {dupes} / {reorder}")
    if arrivals:
        arrivals.sort()
        n = len(arrivals)
        print(f"到达间隔        理论 {PERIOD_MS:.3f} ms")
        print(f"  p50 {arrivals[n // 2]:.2f}   p95 {arrivals[int(n * .95)]:.2f}   "
              f"p99 {arrivals[int(n * .99)]:.2f}   最大 {arrivals[-1]:.1f} ms")
        print(f"  平均 {statistics.fmean(arrivals):.3f}")
    if gaps:
        gaps.sort(key=lambda g: -g[1])
        print(f"最长的几段连续丢包：")
        for start, cnt in gaps[:8]:
            print(f"  seq {start} 起丢 {cnt} 包 ≈ {cnt * PERIOD_MS:.0f} ms")
    # max_gap_ms 只统计「两个真实到达之间」的最大间隔，尾巴上的空等不算。
    verdict = ("发送被冻住过 —— 熄屏/Doze 下这个 App 不可用" if max_gap_ms > 500
               else "没有明显冻结" if max_gap_ms > 0 else "样本不足")
    print(f"最大真实间隔    {max_gap_ms:.0f} ms  ({verdict})")
    print(f"（尾部空等不计入 —— 发包方停了不等于被冻住）")
    return 0


if __name__ == "__main__":
    sys.exit(main())
