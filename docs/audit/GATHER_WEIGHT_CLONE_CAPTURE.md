# Gather layer-weight clone capture `gather-weight-clone-01`

November 28, 2026. This capture answers the question in [capture plan section 4](GATHER_COMMIT_CAPTURE_PLAN.md#4-layer-weight-boundary-in-an-isolated-clone): does the layer weight that `AnimatorLayerWeightCtr` sets inside an Animator update affect that same update's composed pose? The result is **observed in the original**, using an isolated clone. It does not by itself establish live-player parity, and the native Gather gate stays closed.

## Session

- **Client:** the Steam-installed native Linux client, Unity 5.2.4f1, with Steam running normally. Rendering used the process-only Zink configuration from [REFERENCE_RUNTIME](../REFERENCE_RUNTIME.md) with `--single-threaded-rendering`. It was launched with `reference_gather.py --launch --weight-clone`.
- **Profile:** sandbox reference profile, manual slot 1 Adventure `audit`, female player. The user loaded the save; the director created the arm file after the user confirmed the load. There was no gameplay input after arming.
- **Hashes (launch manifest):**
  - probe source: `adcacf54…5903`
  - probe assembly: `bdaa3b69…c7c9`
  - shim: `b0c7f921…1cb8`
  - `UnityEngine.dll`: `f7281619…051b`
  - `Assembly-CSharp.dll`: `56d90949…d7d3`
  - `sharedassets1.assets`: `d9c65f82…3d67`
- **Saves:** before launch, all 14 manual-slot files were hashed into `rebuild/build/gather-probe/manual-checkpoints-pre-weight-clone-20261127.sha256`. After the capture, `sha256sum -c` matched all 14 files, and the file count was unchanged. The user quit without saving.
- **Output:** `pose-captures/gather-weight-clone-01.jsonl`, 13,059,545 bytes, SHA-256 `37a17e900cf1389917bfeeba7a4a79654597a3225c4794ec5cc41d9fa6f6c546`. The end record reads `complete` with 990 frames and no error. The launcher's exit record `gather-weight-clone-01.exit.json` reports return code −9 (signal 9) at `2026-11-28T15:21:37Z`, after the user quit. As with earlier sessions, this note does not attribute the signal to a cause.

## Isolation (observed)

- The clone bound 142 behaviour instances of its own:
  - 52 `AnimatorEventSender`
  - 52 `AnimatorParamCtrl`
  - 2 `AnimatorLayerWeightCtr`
  - 36 `PEAnimatorAudio_Human`
- The live player reported 142 instances. The fail-closed per-frame check found no instance ID shared between the two.
- On every frame, every `m_AnimCtrl` stayed null, every audio `m_Gender` stayed 0, and the clone hierarchy held no component other than its Animator.
- The clone had 83 bones. FullBody is layer 1 of 6.

## Result

On each cycle's exit frame, FullBody leaves `DoNothing` (state 1458450275) and completes its transition to HerbDown (−991286506). On that frame the probe's pre-update weight is 0 and its end-of-frame weight is 1. Pose distance is the RMS over all 83 bone model-space positions:

| Cycle | Exit frame | Exit-frame pose from idle | Next frame from idle | Next-frame step |
|---|---:|---:|---:|---:|
| 0 | 2273 | 0.0021 m | 0.1893 m | 0.1895 m |
| 1 | 2662 | 0.0017 m | 0.2164 m | 0.2163 m |
| 2 | 2933 | 0.0020 m | 0.1802 m | 0.1805 m |

In this clone, the weight set inside an update is reported at end of frame but is **not** applied to that update's pose. It first appears in the next update's pose. This matches the provisional one-update lag in [the entry-pose diagnostic](GATHER_ENTRY_POSE_DIAGNOSTIC.md), and the clone result excludes live IK and gameplay components as its cause.

## Limits

- **Pause interval.** Frames 2439–2658 (203 frames) ran with `timeScale` 0.0001, and the user reports pausing or opening a menu during the run. The probe did not record the menu. This interval stalled cycle 1's entry transition. All three exit frames, and the frames around them, ran at `timeScale` 1.
- **Delta domain.** Ordinary engine updates; the frame deltas around the exit frames were 0.041–0.052 s.
- **Scope.** The probe tests only the `OnStateExit` weight restore at `DoNothing` exit. The `OnStateUpdate` fade timing and the composition of the HerbDown pose itself are not qualified here.
- **No IK.** The clone has no IK receiver. That this makes the IK pass inert is an engine assumption.
- **Thresholds.** The verdict uses fixed thresholds: an exit-frame pose under 0.01 m from idle and a next-frame pose over 0.1 m. They separate the observed values by an order of magnitude; they are not engine constants.

## Analyzer

`rebuild/tools/analyze_gather_weight_clone.py` is offline only. It rejects duplicate JSON keys, incomplete or reordered schedules, mismatched pre-update samples, nonfinite values and scaled time at a boundary. It requires exactly one weight-restore frame per cycle, a `DoNothing` transition before it and stable HerbDown on it. Its synthetic tests cover next-update and same-update classification and these failure cases. On the real capture it reports `next-update` for all three cycles. [The committed report](../reference/gather-20261128/weight-clone-analysis.json) binds the capture and analyzer hashes. Regenerate it to a fresh path with:

```sh
python3 rebuild/tools/analyze_gather_weight_clone.py \
  /home/admin/.local/share/planet-explorers-sandbox-reference/pose-captures/gather-weight-clone-01.jsonl \
  --report rebuild/build/gather-probe/gather-weight-clone-01-analysis-new.json
```
