#!/usr/bin/env python3
"""Offline analyzer for the Gather layer-weight clone capture (pe-gather-weight-clone-1).

Validates the bounded JSONL produced by ReferenceGatherWeightClone.cs and
classifies, per cycle, whether the FullBody weight restored by
AnimatorLayerWeightCtr.OnStateExit reaches the pose in the same update or the
next one. Never launches the game. See docs/audit/GATHER_WEIGHT_CLONE_CAPTURE.md.
"""
import argparse
import hashlib
import json
import math
from pathlib import Path

SCHEMA = 'pe-gather-weight-clone-1'
MAX_BYTES = 64 * 1024 * 1024
DO_NOTHING = 1458450275
HERB_DOWN = -991286506
# Pose distances are RMS model-space bone positions in metres.
NEAR_IDLE = 0.01
MOVED = 0.1


class CaptureError(ValueError):
    pass


def require(value, message):
    if not value:
        raise CaptureError(message)


def unique_keys(pairs):
    out = {}
    for key, value in pairs:
        require(key not in out, f'Duplicate JSON key: {key}')
        out[key] = value
    return out


def finite(value, context):
    require(isinstance(value, (int, float)) and not isinstance(value, bool) and math.isfinite(value), f'Nonfinite {context}')
    return value


def read(path):
    data = Path(path).read_bytes()
    require(len(data) <= MAX_BYTES, 'Capture exceeds byte bound')
    rows = []
    for number, line in enumerate(data.decode('utf-8').splitlines(), 1):
        try:
            rows.append(json.loads(line, object_pairs_hook=unique_keys))
        except json.JSONDecodeError as e:
            raise CaptureError(f'Line {number}: {e}') from None
    return data, rows


def positions(frame, bones):
    model = frame['model']
    require(isinstance(model, list) and len(model) == bones, 'Bone count differs')
    out = []
    for i, m in enumerate(model):
        require(isinstance(m, list) and len(m) == 16, f'Bone {i} matrix shape')
        for v in m:
            finite(v, f'bone {i}')
        out.append((m[3], m[7], m[11]))
    return out


def rms(a, b):
    return math.sqrt(sum((p - q) ** 2 for u, v in zip(a, b) for p, q in zip(u, v)) / len(a))


def validate(rows):
    require(len(rows) >= 3, 'Truncated capture')
    header, ready, end = rows[0], rows[1], rows[-1]
    require(header.get('type') == 'header' and header.get('schema') == SCHEMA, 'Wrong header/schema')
    require(header.get('deltaDomain') == 'engine-ordinary-update', 'Unexpected delta domain')
    cycles, settle, length = (header.get(k) for k in ('cycles', 'settleFrames', 'cycleFrames'))
    require(all(isinstance(v, int) and v > 0 for v in (cycles, settle, length)), 'Invalid schedule bounds')
    require(ready.get('type') == 'cloneReady', 'Missing cloneReady')
    require(ready.get('sourceController') == 'FemaleAnimator2' and ready.get('avatar') == 'FemaleAvatar', 'Wrong source')
    layers = ready.get('layers')
    require(isinstance(layers, list) and layers.count('FullBody') == 1, 'FullBody layer identity')
    full = layers.index('FullBody')
    require(ready.get('fullBodyLayer') == full, 'FullBody index differs')
    bones = ready.get('bones')
    require(isinstance(bones, int) and 2 <= bones <= 512 and len(ready.get('paths', [])) == bones, 'Bone paths differ')
    behaviours = ready.get('cloneBehaviours', {})
    require(behaviours.get('AnimatorLayerWeightCtr', 0) >= 1, 'Clone lacks the layer-weight behaviour')
    require(end.get('type') == 'end' and end.get('reason') == 'complete' and end.get('error') is None, 'Capture did not complete')
    frames = rows[2:-1]
    require(all(r.get('type') == 'frame' for r in frames), 'Unexpected record type')
    require(end.get('frames') == len(frames) == cycles * (settle + length), 'Frame count differs')
    previous = ready.get('frame')
    for index, r in enumerate(frames):
        require(r['frame'] == previous + 1, f'Noncontiguous frame at {r["frame"]}')
        previous = r['frame']
        require((r['cycle'], r['cycleFrame']) == divmod(index, settle + length), f'Schedule order at {r["frame"]}')
        require(r['triggerSetAfterSample'] is (r['cycleFrame'] == settle), f'Trigger schedule at {r["frame"]}')
        require(r['pre']['frame'] == r['frame'], f'Pre-update sample frame at {r["frame"]}')
        for key in ('deltaTime', 'timeScale'):
            finite(r[key], key)
        require(len(r['layers']) == len(layers) == len(r['pre']['weights']), 'Layer count differs')
        for w in r['pre']['weights']:
            finite(w, 'pre weight')
        for layer in r['layers']:
            finite(layer['weight'], 'weight')
            finite(layer['normalizedTime'], 'normalizedTime')
    return full, bones, cycles, settle, frames


def analyze(path):
    data, rows = read(path)
    full, bones, cycles, settle, frames = validate(rows)
    results = []
    for cycle in range(cycles):
        span = [r for r in frames if r['cycle'] == cycle]
        idle = positions(span[settle - 1], bones)
        exits = [k for k, r in enumerate(span) if r['cycleFrame'] > settle and
                 r['pre']['weights'][full] < 0.5 <= r['layers'][full]['weight']]
        require(len(exits) == 1, f'Cycle {cycle}: expected one weight-restore frame, found {len(exits)}')
        k = exits[0]
        require(k + 1 < len(span), f'Cycle {cycle}: no frame after exit')
        before, exit_frame, after = span[k - 1], span[k], span[k + 1]
        layer = exit_frame['layers'][full]
        require(before['layers'][full]['state'] == DO_NOTHING and before['layers'][full]['inTransition'], f'Cycle {cycle}: not a DoNothing exit')
        require(layer['state'] == HERB_DOWN and not layer['inTransition'], f'Cycle {cycle}: exit did not reach HerbDown')
        require(all(r['timeScale'] == 1 for r in (before, exit_frame, after)), f'Cycle {cycle}: scaled time at boundary')
        exit_distance = rms(positions(exit_frame, bones), idle)
        next_distance = rms(positions(after, bones), idle)
        if exit_distance < NEAR_IDLE and next_distance > MOVED:
            verdict = 'next-update'
        elif exit_distance > MOVED:
            verdict = 'same-update'
        else:
            verdict = 'inconclusive'
        results.append({'cycle': cycle, 'exit_frame': exit_frame['frame'],
                        'pre_weight': exit_frame['pre']['weights'][full], 'post_weight': layer['weight'],
                        'delta_time': exit_frame['deltaTime'], 'exit_pose_from_idle_m': exit_distance,
                        'next_pose_from_idle_m': next_distance, 'verdict': verdict})
    verdicts = {r['verdict'] for r in results}
    scaled = [r['frame'] for r in frames if r['timeScale'] != 1]
    return {'schema': 'pe-gather-weight-clone-analysis-1', 'capture_sha256': hashlib.sha256(data).hexdigest(),
            'capture_bytes': len(data), 'analyzer_sha256': hashlib.sha256(Path(__file__).read_bytes()).hexdigest(),
            'frames': len(frames), 'bones': bones, 'thresholds_m': {'near_idle': NEAR_IDLE, 'moved': MOVED},
            'scaled_time_frames': {'count': len(scaled), 'first': scaled[0] if scaled else None, 'last': scaled[-1] if scaled else None},
            'cycles': results, 'verdict': verdicts.pop() if len(verdicts) == 1 else 'mixed',
            'limits': ['Isolated clone without IK receivers; not live-player parity',
                       'Tests only the OnStateExit weight restore at FullBody DoNothing exit']}


def main(argv=None):
    p = argparse.ArgumentParser(description=__doc__)
    p.add_argument('capture', type=Path)
    p.add_argument('--report', type=Path, help='fresh JSON report path')
    a = p.parse_args(argv)
    try:
        report = analyze(a.capture)
        if a.report:
            with a.report.open('x') as f:
                json.dump(report, f, indent=2)
                f.write('\n')
    except (OSError, CaptureError, KeyError, TypeError, IndexError, UnicodeDecodeError) as e:
        p.error(str(e))
    print(json.dumps({'verdict': report['verdict'], 'cycles': [(c['exit_frame'], c['verdict']) for c in report['cycles']]}))


if __name__ == '__main__':
    main()
