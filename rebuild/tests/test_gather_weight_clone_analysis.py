#!/usr/bin/env python3
import json
from pathlib import Path
import sys
import tempfile
import unittest
sys.path.insert(0, str(Path(__file__).resolve().parents[1] / 'tools'))
import analyze_gather_weight_clone as tool

SETTLE, LENGTH, EXIT = 3, 6, 2  # exit two frames after the trigger frame
BONES = 2


def matrix(offset):
    return [1, 0, 0, offset, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1]


def capture(lag=True, cycles=2, scaled_exit=False):
    rows = [{'type': 'header', 'schema': tool.SCHEMA, 'cycles': cycles, 'settleFrames': SETTLE, 'cycleFrames': LENGTH,
             'deltaDomain': 'engine-ordinary-update'},
            {'type': 'cloneReady', 'frame': 99, 'sourceController': 'FemaleAnimator2', 'avatar': 'FemaleAvatar',
             'bones': BONES, 'fullBodyLayer': 1, 'layers': ['Base Layer', 'FullBody'], 'paths': ['', 'Bip01'],
             'cloneBehaviours': {'AnimatorLayerWeightCtr': 2}}]
    frame = 100
    for cycle in range(cycles):
        for step in range(SETTLE + LENGTH):
            exit_step = SETTLE + EXIT
            pre = 1.0 if step > exit_step else 0.0
            post = 1.0 if step >= exit_step else 0.0
            state = tool.HERB_DOWN if step >= exit_step else tool.DO_NOTHING
            moved = step > exit_step if lag else step >= exit_step
            rows.append({'type': 'frame', 'frame': frame, 'cycle': cycle, 'cycleFrame': step,
                         'triggerSetAfterSample': step == SETTLE, 'deltaTime': 0.04,
                         'timeScale': 0.0001 if scaled_exit and step == exit_step else 1,
                         'pre': {'frame': frame, 'deltaTime': 0.04, 'timeScale': 1, 'weights': [1.0, pre]},
                         'layers': [{'weight': 1.0, 'state': 1, 'normalizedTime': 0.1, 'inTransition': False},
                                    {'weight': post, 'state': state, 'normalizedTime': 0.2,
                                     'inTransition': SETTLE < step < exit_step}],
                         'model': [matrix(0.5 if moved else 0.0), matrix(0.5 if moved else 0.0)]})
            frame += 1
    rows.append({'type': 'end', 'reason': 'complete', 'frames': cycles * (SETTLE + LENGTH), 'error': None})
    return rows


class WeightCloneAnalysisTests(unittest.TestCase):
    def setUp(self):
        self.temp = tempfile.TemporaryDirectory()
        self.path = Path(self.temp.name) / 'capture.jsonl'

    def tearDown(self):
        self.temp.cleanup()

    def write(self, rows):
        self.path.write_text(''.join(json.dumps(r) + '\n' for r in rows))
        return self.path

    def test_next_update_lag_is_classified(self):
        report = tool.analyze(self.write(capture(lag=True)))
        self.assertEqual(report['verdict'], 'next-update')
        self.assertEqual([c['exit_frame'] for c in report['cycles']], [105, 114])

    def test_same_update_application_is_classified(self):
        self.assertEqual(tool.analyze(self.write(capture(lag=False)))['verdict'], 'same-update')

    def test_incomplete_capture_fails_closed(self):
        rows = capture()
        rows[-1]['reason'] = 'time-limit'
        with self.assertRaises(tool.CaptureError):
            tool.analyze(self.write(rows))

    def test_missing_frame_fails_closed(self):
        rows = capture()
        del rows[5]
        with self.assertRaises(tool.CaptureError):
            tool.analyze(self.write(rows))

    def test_scaled_time_at_boundary_fails_closed(self):
        with self.assertRaises(tool.CaptureError):
            tool.analyze(self.write(capture(scaled_exit=True)))

    def test_duplicate_key_rejected(self):
        self.path.write_text('{"type":"header","type":"header"}\n')
        with self.assertRaises(tool.CaptureError):
            tool.analyze(self.path)


if __name__ == '__main__':
    unittest.main()
