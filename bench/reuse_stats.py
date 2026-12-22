"""Summarise the server's per-request "[req]" lines: how much prefill time went into tokens a rewindable
prefix cache (checkpoints / conversation slots) could have reused.

   python -I bench/reuse_stats.py [server.log ...]      (default: dist/tokenkessel/run/server.log)

mode cold  = nothing cached (first request after start)
mode reuse = prompt extended the cached history -> only the new tokens were prefilled
mode full  = prompt diverged -> all tokens prefilled although the first `common` matched
"Avoidable" = common - reused tokens per request, timed at that request's own prefill rate (upper bound for
checkpoints; a request from a different conversation has small `common` and would need conversation slots instead).
"""
import re
import sys
from collections import Counter, defaultdict

LINE = re.compile(r'^\[req\] (\S+ \S+) (\S+) ua="([^"]*)" \| mode=(\w+) prompt=(\d+) reused=(\d+) common=(\d+) '
                  r'cached=(\d+) prefilled=(\d+) prefill=(\d+)ms .*?gen=(\d+) decode=(\d+)ms')


def main():
    paths = sys.argv[1:] or ['dist/tokenkessel/run/server.log']
    rows = []
    for p in paths:
        for line in open(p, encoding='utf-8', errors='replace'):
            m = LINE.match(line)
            if m:
                ts, ep, ua, mode, P, reused, common, cached, pre, pms, gen, dms = m.groups()
                rows.append(dict(ts=ts, ep=ep, ua=ua, mode=mode, P=int(P), reused=int(reused), common=int(common),
                                 cached=int(cached), pre=int(pre), pms=int(pms), gen=int(gen), dms=int(dms)))
    if not rows:
        print('no [req] lines found')
        return
    print(f'{len(rows)} requests, {rows[0]["ts"]} .. {rows[-1]["ts"]}')
    by_mode = defaultdict(lambda: Counter())
    avoid_ms = 0.0
    big_full = []
    for r in rows:
        c = by_mode[r['mode']]
        c['n'] += 1
        c['prefilled'] += r['pre']
        c['prefill_ms'] += r['pms']
        c['decode_ms'] += r['dms']
        c['gen'] += r['gen']
        av = r['common'] - r['reused']
        if av > 0 and r['pre'] > 0:
            ms = r['pms'] * av / r['pre']
            avoid_ms += ms
            c['avoid_tok'] += av
            c['avoid_ms'] += ms
            if r['mode'] == 'full' and ms > 2000:
                big_full.append((r, ms))
    tot_pre = sum(c['prefill_ms'] for c in by_mode.values())
    tot_dec = sum(c['decode_ms'] for c in by_mode.values())
    print(f'{"mode":6s} {"reqs":>5s} {"prefilled tok":>14s} {"prefill s":>10s} {"decode s":>9s} {"avoidable tok":>14s} {"avoidable s":>12s}')
    for mode in ('cold', 'reuse', 'full'):
        c = by_mode.get(mode)
        if c:
            print(f'{mode:6s} {c["n"]:5d} {c["prefilled"]:14d} {c["prefill_ms"] / 1e3:10.1f} {c["decode_ms"] / 1e3:9.1f}'
                  f' {c["avoid_tok"]:14d} {c["avoid_ms"] / 1e3:12.1f}')
    print(f'total prefill {tot_pre / 1e3:.1f} s, decode {tot_dec / 1e3:.1f} s; '
          f'avoidable with checkpoints <= {avoid_ms / 1e3:.1f} s ({100 * avoid_ms / max(tot_pre, 1):.0f} % of prefill)')
    small_common = [r for r in rows if r['mode'] == 'full' and r['common'] < 0.5 * r['P'] and r['cached'] > 0]
    if small_common:
        s = sum(r['pms'] for r in small_common)
        print(f'full re-prefills with < 50 % common prefix (other conversation -> needs slots): '
              f'{len(small_common)} requests, {s / 1e3:.1f} s prefill')
    print('clients:', ', '.join(f'{ua or "-"} x{n}' for ua, n in Counter(r['ua'] for r in rows).most_common()))
    if big_full:
        print('largest avoidable full re-prefills:')
        for r, ms in sorted(big_full, key=lambda x: -x[1])[:10]:
            print(f'  {r["ts"]} prompt={r["P"]} common={r["common"]} cached={r["cached"]} prefill={r["pms"] / 1e3:.1f}s '
                  f'avoidable~{ms / 1e3:.1f}s ua={r["ua"]}')


if __name__ == '__main__':
    main()
