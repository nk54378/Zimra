#!/usr/bin/env python3
"""
Offline chord, drum-groove and melody harvester for Zimra (PracticeAudio.cs / PracticeMelody.cs).

Put reference songs in refs/<genre>/ next to this script (sub-folders inside a genre folder are fine),
e.g. refs/riddim_liquid/song.mp3, refs/bass_house/live/track.wav, then run:

    python3 harvest_audio.py              # quick (HPSS separation)
    python3 harvest_audio.py --demucs     # much cleaner drums and melodies (needs `pip install demucs`)

The result goes to Assets/PracticeSamples/harvested_patterns.json (the first place the game looks).
Already-analysed songs are cached, so re-running only processes new or changed files.
"""

import argparse
import json
import re
import subprocess
import sys
import traceback
from pathlib import Path

import librosa
import numpy as np
from scipy.signal import butter, find_peaks, sosfiltfilt

SR = 22050
HOP = 256
AUDIO_EXTS = {".wav", ".mp3", ".flac", ".ogg", ".m4a", ".aiff", ".aif"}
SCRIPT_VERSION = 3  # Bump to invalidate the per-track result cache
NOTE_NAMES = ["C", "Db", "D", "Eb", "E", "F", "Gb", "G", "Ab", "A", "Bb", "B"]

# Exact case-sensitive IDs from ChordLib in PracticeAudio.cs:
# (id, root_semitone_in_major, intervals, complexity_penalty)
CHORD_TEMPLATES = [
    # Diatonic triads (no penalty)
    ("I",       0,  [0, 4, 7],      0.00),
    ("ii",      2,  [0, 3, 7],      0.00),
    ("iii",     4,  [0, 3, 7],      0.00),
    ("IV",      5,  [0, 4, 7],      0.00),
    ("V",       7,  [0, 4, 7],      0.00),
    ("vi",      9,  [0, 3, 7],      0.00),
    ("viidim",  11, [0, 3, 6],      0.05),

    # Diatonic 7ths (small penalty so triads win unless the 7th is clearly audible)
    ("Imaj7",   0,  [0, 4, 7, 11],  0.035),
    ("ii7",     2,  [0, 3, 7, 10],  0.035),
    ("iii7",    4,  [0, 3, 7, 10],  0.035),
    ("IVmaj7",  5,  [0, 4, 7, 11],  0.035),
    ("V7",      7,  [0, 4, 7, 10],  0.035),
    ("vi7",     9,  [0, 3, 7, 10],  0.035),

    # Borrowed / Modal Mixture & Secondary Dominants
    ("iv",      5,  [0, 3, 7],      0.06),
    ("iv7",     5,  [0, 3, 7, 10],  0.075),
    ("bIII",    3,  [0, 4, 7],      0.06),
    ("bVImaj7", 8,  [0, 4, 7, 11],  0.065),
    ("bVII",    10, [0, 4, 7],      0.055),
    ("VI7",     9,  [0, 4, 7, 10],  0.07),
    ("II7",     2,  [0, 4, 7, 10],  0.07),
    ("III7",    4,  [0, 4, 7, 10],  0.065),
    ("#ivdim7", 6,  [0, 3, 6, 9],   0.085),
    ("bII7",    1,  [0, 4, 7, 10],  0.085),
]

# Krumhansl-Schmuckler major profile (minor tracks automatically map to relative major, anchoring on "vi")
KS_MAJOR = np.array([6.35, 2.23, 3.48, 2.33, 4.38, 4.09, 2.52, 5.19, 2.39, 3.66, 2.29, 2.88])
KS_MAJOR /= np.linalg.norm(KS_MAJOR)
KS_MINOR = np.array([6.33, 2.68, 3.52, 5.38, 2.60, 3.53, 2.54, 4.75, 3.98, 2.69, 3.34, 3.17])
KS_MINOR /= np.linalg.norm(KS_MINOR)


def slugify(text: str) -> str:
    s = re.sub(r"[^a-zA-Z0-9]+", "_", text.strip().lower()).strip("_")
    return s[:36] or "track"


def tempo_band_for(bpm: int) -> int:
    return 0 if bpm < 75 else 1 if bpm < 105 else 2 if bpm < 130 else 3


def bandpass(y: np.ndarray, low_hz: float, high_hz: float, sr: int = SR, order: int = 4) -> np.ndarray:
    nyq = sr * 0.5
    lo = max(10.0, low_hz) / nyq
    hi = min(nyq * 0.96, high_hz) / nyq
    if lo >= hi:
        return np.zeros_like(y)
    sos = butter(order, [lo, hi], btype="bandpass", output="sos")
    return sosfiltfilt(sos, y)


def lowpass(y: np.ndarray, cutoff_hz: float, sr: int = SR, order: int = 4) -> np.ndarray:
    sos = butter(order, min(cutoff_hz, sr * 0.45) / (sr * 0.5), btype="lowpass", output="sos")
    return sosfiltfilt(sos, y)


def onset_curve(y: np.ndarray, hop: int = HOP) -> np.ndarray:
    rms = librosa.feature.rms(y=y, frame_length=1024, hop_length=hop)[0]
    diff = np.maximum(0.0, np.diff(rms, prepend=rms[0]))
    peak = float(np.max(diff))
    return diff / peak if peak > 1e-6 else diff


def separate_with_demucs(audio_path: Path, cache_dir: Path) -> dict[str, Path] | None:
    # cache_dir is already per-genre, so two songs called "intro.mp3" in different genres don't collide
    stem_dir = cache_dir / "htdemucs" / audio_path.stem
    needed = {k: stem_dir / f"{k}.wav" for k in ("drums", "bass", "other", "vocals")}
    if all(p.exists() for p in needed.values()):
        return needed

    cache_dir.mkdir(parents=True, exist_ok=True)
    cmd = [sys.executable, "-m", "demucs", "-n", "htdemucs", "-o", str(cache_dir), str(audio_path)]
    print(f"  [demucs] Separating {audio_path.name}...")
    res = subprocess.run(cmd, capture_output=True, text=True)
    if res.returncode != 0 or not all(p.exists() for p in needed.values()):
        last = (res.stderr or "").strip().splitlines()[-1:] or ["unknown error"]
        print(f"  [demucs] Failed ({last[0]}); falling back to HPSS.")
        return None
    return needed


GENRE_BPM_RANGE = {
    "chill_lofi":    (65, 100),
    "dembow":        (85, 120),
    "amapiano":      (100, 122),
    "afro_swing":    (95, 122),
    "bass_house":    (118, 136),
    "prog_house":    (118, 136),
    "house":         (116, 136),
    "ukg_2step":     (124, 142),
    "riddim_liquid": (128, 165),
    "liquid_riddim": (128, 165),
    "adv_halftime":  (128, 185),
    "liquid_half":   (128, 185),
    "halftime":      (128, 185),
    "dnb_liquid":    (158, 185),
    "dnb":           (158, 185),
}

def estimate_beats_and_downbeat(y_full: np.ndarray, y_drums: np.ndarray, genre: str) -> tuple[int, np.ndarray]:
    g_key = genre.lower()
    prior_bpm = {
        "chill_lofi": 80.0,
        "amapiano": 113.0,
        "afro_swing": 108.0,
        "dembow": 105.0,
        "bass_house": 128.0,
        "prog_house": 128.0,
        "house": 126.0,
        "ukg_2step": 132.0,
        "riddim_liquid": 144.0,
        "liquid_riddim": 144.0,
        "adv_halftime": 150.0,
        "liquid_half": 145.0,
        "halftime": 145.0,
        "dnb_liquid": 172.0,
        "dnb": 172.0,
    }.get(g_key, 120.0)

    full_oenv = librosa.onset.onset_strength(y=y_drums, sr=SR, hop_length=HOP)
    kick_oenv = librosa.onset.onset_strength(
        y=y_drums, sr=SR, hop_length=HOP, n_fft=2048, fmin=40, fmax=160, n_mels=6
    )
    full_oenv /= max(1e-6, float(np.max(full_oenv)))
    kick_oenv /= max(1e-6, float(np.max(kick_oenv)))

    # Pure kick flux on dembow prevents the 3-3-2 snare from triggering a 4/3 tempo lock
    oenv = kick_oenv if g_key == "dembow" else (0.60 * kick_oenv + 0.40 * full_oenv)
    tightness = 200 if g_key == "dembow" else 120

    tempo, beat_frames = librosa.beat.beat_track(
        onset_envelope=oenv, sr=SR, hop_length=HOP, start_bpm=prior_bpm, tightness=tightness
    )
    beat_times = librosa.frames_to_time(beat_frames, sr=SR, hop_length=HOP)
    if len(beat_times) < 16:
        return int(round(float(np.atleast_1d(tempo)[0]))), beat_times

    # Enforce genre tempo octave (fixes 73 -> 146 on riddim, 88 -> 176 on halftime)
    grid_bpm = 60.0 / max(1e-4, float(np.median(np.diff(beat_times))))
    lo_bpm, hi_bpm = GENRE_BPM_RANGE.get(g_key, (70, 180))

    if grid_bpm < lo_bpm and grid_bpm * 2.0 <= hi_bpm + 10:
        mids = 0.5 * (beat_times[:-1] + beat_times[1:])
        beat_times = np.sort(np.concatenate([beat_times, mids]))
        grid_bpm *= 2.0
    elif grid_bpm > hi_bpm and grid_bpm * 0.5 >= lo_bpm - 10:
        beat_times = beat_times[::2]
        grid_bpm *= 0.5

    bpm = int(round(grid_bpm))
    beat_frames = librosa.time_to_frames(beat_times, sr=SR, hop_length=HOP)

    # Find best bar-1 downbeat phase (0..3) using kick energy + harmonic change flux
    kick_env = onset_curve(bandpass(y_drums, 35, 130))
    chroma = librosa.feature.chroma_cqt(y=y_full, sr=SR, hop_length=HOP)
    chroma_flux = np.sum(np.abs(np.diff(chroma, axis=1, prepend=chroma[:, :1])), axis=0)
    chroma_flux /= max(1e-6, float(np.max(chroma_flux)))

    phase_scores = []
    for phase in range(4):
        idxs = beat_frames[phase::4]
        k_score = float(np.mean([np.max(kick_env[max(0, f - 2):f + 3]) for f in idxs]))
        c_score = float(np.mean([np.max(chroma_flux[max(0, f - 2):f + 3]) for f in idxs]))
        phase_scores.append(k_score * 0.65 + c_score * 0.35)

    best_phase = int(np.argmax(phase_scores))
    return bpm, beat_times[best_phase:]


def build_chord_vectors(tonic: int) -> list[tuple[str, int, np.ndarray, float]]:
    vecs = []
    for cid, offset, intervals, penalty in CHORD_TEMPLATES:
        v = np.zeros(12, dtype=np.float32)
        root_pc = (tonic + offset) % 12
        for idx, iv in enumerate(intervals):
            pc = (root_pc + iv) % 12
            # Slight weight boost on root and 3rd for clearer quality discrimination
            v[pc] = 1.25 if idx == 0 else (1.10 if idx == 1 else 1.0)
        v /= np.linalg.norm(v)
        vecs.append((cid, root_pc, v, penalty))
    return vecs


def extract_chords(y_harm: np.ndarray, y_bass: np.ndarray, beat_times: np.ndarray) -> tuple[str, list[str], float]:
    # Note: beat_times must start on a downbeat (estimate_beats_and_downbeat guarantees this)
    n_bars = (len(beat_times) - 1) // 4
    if n_bars < 4:
        return "C", [], 0.0

    chroma_full = librosa.feature.chroma_cqt(y=y_harm, sr=SR, hop_length=HOP)
    chroma_bass = librosa.feature.chroma_cqt(y=lowpass(y_bass, 280), sr=SR, hop_length=HOP, fmin=librosa.note_to_hz("C1"))

    # Global key estimation (major + minor; minor maps to relative major so minor roots anchor on "vi")
    mean_harm = np.mean(chroma_full, axis=1)
    mean_bass = np.mean(chroma_bass, axis=1)
    mean_harm /= max(1e-6, float(np.linalg.norm(mean_harm)))
    mean_bass /= max(1e-6, float(np.linalg.norm(mean_bass)))
    key_vec = 0.65 * mean_harm + 0.35 * mean_bass
    key_vec /= max(1e-6, float(np.linalg.norm(key_vec)))

    maj_scores = [float(np.dot(np.roll(KS_MAJOR, k), key_vec)) for k in range(12)]
    min_scores = [float(np.dot(np.roll(KS_MINOR, k), key_vec)) for k in range(12)]
    if max(min_scores) > max(maj_scores):
        tonic = (int(np.argmax(min_scores)) + 3) % 12
    else:
        tonic = int(np.argmax(maj_scores))

    templates = build_chord_vectors(tonic)
    bar_chords: list[str] = []
    bar_confs: list[float] = []
    bar_energies: list[float] = []

    for b in range(n_bars):
        t0, t1 = beat_times[b * 4], beat_times[b * 4 + 4]
        f0 = librosa.time_to_frames(t0, sr=SR, hop_length=HOP)
        f1 = max(f0 + 1, librosa.time_to_frames(t1, sr=SR, hop_length=HOP))

        c_vec = np.mean(chroma_full[:, f0:f1], axis=1)
        b_vec = np.mean(chroma_bass[:, f0:f1], axis=1)
        # Chroma is normalised per frame, so its mean is near-constant; use real loudness for "drop" detection
        i0, i1 = int(t0 * SR), int(t1 * SR)
        energy = float(np.sqrt(np.mean(y_harm[i0:i1] ** 2))) if i1 > i0 else 0.0
        bar_energies.append(energy)

        c_norm = float(np.linalg.norm(c_vec))
        b_norm = float(np.linalg.norm(b_vec))
        if c_norm < 1e-5:
            bar_chords.append("I")
            bar_confs.append(0.0)
            continue

        c_u = c_vec / c_norm
        b_u = b_vec / b_norm if b_norm > 1e-5 else np.zeros(12)

        best_id, best_sc = "I", -1e9
        for cid, root_pc, tmpl, penalty in templates:
            sim = float(np.dot(c_u, tmpl))
            bass_bonus = 0.22 * float(b_u[root_pc])
            sc = 0.78 * sim + bass_bonus - penalty
            if sc > best_sc:
                best_sc, best_id = sc, cid

        bar_chords.append(best_id)
        bar_confs.append(max(0.0, min(1.0, best_sc)))

    # Pick the highest-confidence, high-energy 8-bar (or 4-bar) window
    win = 8 if n_bars >= 8 else 4
    e_med = float(np.median(bar_energies))
    best_start, best_win_score = 0, -1e9

    for start in range(0, n_bars - win + 1, 2):
        seg_conf = float(np.mean(bar_confs[start:start + win]))
        seg_energy = float(np.mean(bar_energies[start:start + win]))
        seg_chords = bar_chords[start:start + win]

        # Reward loops that repeat cleanly in the track or have healthy harmonic motion
        repeat_bonus = 0.0
        if start + win * 2 <= n_bars:
            matches = sum(a == b for a, b in zip(seg_chords, bar_chords[start + win:start + win * 2]))
            repeat_bonus = 0.15 * (matches / win)
        variety_bonus = 0.06 if 2 <= len(set(seg_chords)) <= 6 else -0.05
        energy_bonus = 0.08 if seg_energy >= e_med else -0.05

        total = seg_conf + repeat_bonus + variety_bonus + energy_bonus
        if total > best_win_score:
            best_win_score, best_start = total, start

    chosen = bar_chords[best_start:best_start + win]
    conf = float(np.mean(bar_confs[best_start:best_start + win]))

    # Collapse 8-bar sequence to 4 bars if halves are identical
    if len(chosen) == 8 and chosen[:4] == chosen[4:]:
        chosen = chosen[:4]

    return NOTE_NAMES[tonic], chosen, round(conf, 3)


def extract_drums(y_drums: np.ndarray, beat_times: np.ndarray, genre: str = "", debug: bool = False) -> dict | None:
    n_bars = (len(beat_times) - 1) // 4
    if n_bars < 4:
        return None

    hop_d = 128  # ~5.8 ms resolution for crisp 16th-note snapping

    # Kick: spectral flux finds exact attack timing; 35-115 Hz sub RMS verifies real sub weight
    y_kick = bandpass(y_drums, 35, 115)
    k_rms = librosa.feature.rms(y=y_kick, frame_length=256, hop_length=hop_d)[0]
    k_rms /= max(1e-6, float(np.max(k_rms)))
    k_env = librosa.onset.onset_strength(
        y=y_drums, sr=SR, hop_length=hop_d, n_fft=2048, fmin=40, fmax=160, n_mels=6
    )
    k_env /= max(1e-6, float(np.max(k_env)))

    # Snare/Clap & Hats: band-limited spectral flux
    s_env = librosa.onset.onset_strength(
        y=y_drums, sr=SR, hop_length=hop_d, n_fft=512, fmin=800, fmax=3200, n_mels=24
    )
    s_env /= max(1e-6, float(np.max(s_env)))

    h_env = librosa.onset.onset_strength(
        y=y_drums, sr=SR, hop_length=hop_d, n_fft=512, fmin=6200, fmax=10500, n_mels=20
    )
    h_env /= max(1e-6, float(np.max(h_env)))

    y_hat = bandpass(y_drums, 6200, 10500)
    h_rms = librosa.feature.rms(y=y_hat, frame_length=256, hop_length=hop_d)[0]
    h_rms /= max(1e-6, float(np.max(h_rms)))

    y_snare_body = bandpass(y_drums, 900, 3200)
    s_body_rms = librosa.feature.rms(y=y_snare_body, frame_length=256, hop_length=hop_d)[0]
    s_body_rms /= max(1e-6, float(np.max(s_body_rms)))

    # Pick ONE contiguous 8-bar steady drop window (weighted toward real kick energy, not cymbal builds)
    bar_drum = np.zeros(n_bars)
    bar_kick = np.zeros(n_bars)
    for b in range(n_bars):
        i0, i1 = int(beat_times[b * 4] * SR), int(beat_times[b * 4 + 4] * SR)
        if i1 > i0:
            bar_drum[b] = float(np.sqrt(np.mean(y_drums[i0:i1] ** 2)))
            bar_kick[b] = float(np.sqrt(np.mean(y_kick[i0:i1] ** 2)))

    bar_drum /= max(1e-6, float(np.max(bar_drum)))
    bar_kick /= max(1e-6, float(np.max(bar_kick)))
    bar_energy = 0.55 * bar_drum + 0.45 * bar_kick

    win_bars = min(8, n_bars)
    best_b0, best_score = 0, -1e9
    for b0 in range(0, n_bars - win_bars + 1):
        seg = bar_energy[b0 : b0 + win_bars]
        score = float(np.mean(seg)) - 0.75 * float(np.std(seg))
        if score > best_score:
            best_score, best_b0 = score, b0

    # Lock a rigid constant-tempo grid over the 8-bar drop window (eliminates beat_track wobble)
    w_beats = beat_times[best_b0 * 4 : (best_b0 + win_bars) * 4 + 1]
    p_init, t0_init = np.polyfit(np.arange(len(w_beats)), w_beats, 1)
    p_init, t0_init = float(p_init), float(t0_init)

    min_dist = max(2, int(round((p_init / 4.0) * 0.65 * SR / hop_d)))
    k_peaks, _ = find_peaks(k_env, height=0.14, distance=min_dist, prominence=0.06)
    s_peaks, _ = find_peaks(s_env, height=0.14, distance=min_dist, prominence=0.06)

    t_w0, t_w1 = float(w_beats[0]), float(w_beats[-1])
    kt = librosa.frames_to_time(k_peaks, sr=SR, hop_length=hop_d)
    st = librosa.frames_to_time(s_peaks, sr=SR, hop_length=hop_d)
    km = (kt >= t_w0) & (kt <= t_w1)
    sm = (st >= t_w0) & (st <= t_w1)
    anchor_t = np.concatenate([kt[km], st[sm]])
    anchor_w = np.concatenate([k_env[k_peaks[km]], s_env[s_peaks[sm]] * 0.8])

    best_p, best_t0 = p_init, t0_init
    if len(anchor_t) >= 8 and float(np.sum(anchor_w)) > 1e-6:
        w_norm = anchor_w / float(np.sum(anchor_w))
        best_coh = -1.0
        for scale in np.linspace(0.988, 1.012, 49):
            p_cand = p_init * float(scale)
            rel = anchor_t - t0_init
            coh_q = abs(np.sum(w_norm * np.exp(2j * np.pi * rel / p_cand)))
            coh_16 = abs(np.sum(w_norm * np.exp(2j * np.pi * rel / (p_cand / 4.0))))
            coh = 0.65 * coh_q + 0.35 * coh_16
            if coh > best_coh:
                best_coh, best_p = coh, p_cand

        step_p = best_p / 4.0
        phase_16 = float(np.angle(np.sum(w_norm * np.exp(2j * np.pi * (anchor_t - t0_init) / step_p))))
        best_t0 = t0_init + (phase_16 / (2.0 * np.pi)) * step_p

    rigid_beats = best_t0 + np.arange(win_bars * 4 + 1) * best_p
    step_dur = best_p / 4.0

    def pick_band_grid(
        env: np.ndarray,
        height: float,
        measure_hat_tail: bool = False,
        snare_body: np.ndarray | None = None,
        kick_body: np.ndarray | None = None,
    ):
        peaks, _ = find_peaks(env, height=height, distance=min_dist, prominence=height * 0.45)
        peak_times = librosa.frames_to_time(peaks, sr=SR, hop_length=hop_d)

        strength = np.zeros(16)
        counts = np.zeros(16)
        tail_vals = [[] for _ in range(16)]
        swing_vals = []

        for b in range(win_bars):
            bar_t0 = float(rigid_beats[b * 4])
            bar_t1 = float(rigid_beats[b * 4 + 4])
            i0 = int(np.searchsorted(peak_times, bar_t0 - step_dur * 0.38))
            i1 = int(np.searchsorted(peak_times, bar_t1 - step_dur * 0.38))

            for pi in range(i0, i1):
                t_p = peak_times[pi]
                f_p = int(peaks[pi])

                pos16 = (t_p - bar_t0) / step_dur
                nearest = round(pos16)
                if abs(pos16 - nearest) > 0.38:
                    continue

                step = int(nearest) % 16
                if snare_body is not None:
                    b0 = min(len(snare_body) - 1, f_p + 2)
                    b1 = min(len(snare_body), f_p + 10)
                    strength[step] += float(np.mean(snare_body[b0:b1])) if b1 > b0 else 0.0
                elif kick_body is not None:
                    b1 = min(len(kick_body), f_p + 10)
                    strength[step] += float(np.max(kick_body[f_p:b1])) if b1 > f_p else 0.0
                else:
                    strength[step] += float(env[f_p])
                counts[step] += 1

                if measure_hat_tail:
                    if step % 2 == 1:
                        est_sw = (pos16 - nearest) * 2.0
                        if -0.05 <= est_sw <= 0.32:
                            swing_vals.append(est_sw)

                    f_t0 = min(len(h_rms) - 1, f_p + max(2, int(round(step_dur * 0.45 * SR / hop_d))))
                    f_t1 = min(len(h_rms), f_p + max(3, int(round(step_dur * 1.00 * SR / hop_d))))
                    if f_t1 > f_t0:
                        tail_vals[step].append(float(np.mean(h_rms[f_t0:f_t1])))

        max_s = float(np.max(strength))
        norm_s = strength / max_s if max_s > 1e-6 else strength
        hit_rate = counts / max(1, win_bars)
        med_tail = np.array([float(np.median(v)) if v else 0.0 for v in tail_vals])
        max_t = float(np.max(med_tail))
        norm_tail = med_tail / max_t if max_t > 1e-6 else med_tail
        return norm_s, hit_rate, norm_tail, swing_vals

    k_s, k_rate, _, _ = pick_band_grid(k_env, height=0.14, kick_body=k_rms)
    s_s, s_rate, _, _ = pick_band_grid(s_env, height=0.14, snare_body=s_body_rms)
    h_s, h_rate, h_tail, swing_offsets = pick_band_grid(h_env, height=0.10, measure_hat_tail=True)

    def roll_all(shift: int):
        nonlocal k_s, k_rate, s_s, s_rate, h_s, h_rate, h_tail
        k_s, k_rate = np.roll(k_s, shift), np.roll(k_rate, shift)
        s_s, s_rate = np.roll(s_s, shift), np.roll(s_rate, shift)
        h_s, h_rate, h_tail = np.roll(h_s, shift), np.roll(h_rate, shift), np.roll(h_tail, shift)

    # 1) Snap strongest quarter-note pulse onto 0, 4, 8, 12 (kick-weighted so dembow snares can't pull it)
    sub_scores = [
        float(np.sum(k_s[[p, p + 4, p + 8, p + 12]])) + 0.45 * float(np.sum(s_s[[p, p + 4, p + 8, p + 12]]))
        for p in range(4)
    ]
    best_sub = int(np.argmax(sub_scores))
    if best_sub != 0:
        roll_all(-best_sub)

    # 2) Rotate bar phase so halftime anchors snare on Beat 3 (8), dembow anchors 3-3-2 on (3,6,11,14),
    #    and standard 4/4 anchors backbeat on Beats 2 & 4 (4, 12)
    g_key = genre.lower()
    is_halftime = g_key in {"adv_halftime", "halftime", "liquid_riddim", "riddim_liquid", "liquid_half"}
    if g_key == "dembow":
        score_a = float(np.sum(s_s[[3, 6, 11, 14]] ** 2))
        score_b = float(np.sum(s_s[[7, 10, 15, 2]] ** 2))
        if score_b > score_a:
            roll_all(4)
    elif is_halftime:
        beat_s = [float(s_s[0]), float(s_s[4]), float(s_s[8]), float(s_s[12])]
        snare_beat = [0, 4, 8, 12][int(np.argmax(beat_s))]
        shift = (8 - snare_beat) % 16
        if shift != 0:
            roll_all(shift)
    else:
        if s_s[0] > 0.45 and s_s[8] > 0.45 and (s_s[0] + s_s[8]) > 1.25 * (s_s[4] + s_s[12]):
            roll_all(4)

    if debug:
        print(f"  [debug] drop bars {best_b0}..{best_b0 + win_bars - 1} | locked BPM: {60.0 / best_p:.2f}")
        print(f"  [debug] K: {np.round(k_s, 2).tolist()}")
        print(f"  [debug] S: {np.round(s_s, 2).tolist()}")
        print(f"  [debug] H: {np.round(h_s, 2).tolist()}")
        print(f"  [debug] T: {np.round(h_tail, 2).tolist()}")

    kick16 = [i for i in range(16) if k_s[i] >= 0.50 and k_rate[i] >= 0.50] or [0, 8]
    snare16 = [i for i in range(16) if s_s[i] >= 0.65 and s_rate[i] >= 0.55] or [4, 12]

    if all(st in kick16 for st in (0, 4, 8, 12)) and 4 in snare16 and 12 in snare16:
        if 0 in snare16 and s_s[0] < 0.78 * min(s_s[4], s_s[12]):
            snare16.remove(0)
        if 8 in snare16 and s_s[8] < 0.78 * min(s_s[4], s_s[12]):
            snare16.remove(8)

    hat_candidates = [i for i in range(16) if h_s[i] >= 0.25 and h_rate[i] >= 0.35]
    if hat_candidates:
        non_snare = [i for i in hat_candidates if i not in snare16]
        if non_snare:
            cand_max = max(1e-6, max(float(h_tail[i]) for i in non_snare))
            rel_tail = {i: float(h_tail[i]) / cand_max for i in non_snare}
            low_ref = float(np.percentile(list(rel_tail.values()), 25))
            open_hat16 = [i for i in non_snare if rel_tail[i] >= max(0.38, low_ref * 1.60)]
        else:
            open_hat16 = []
        hat16 = [i for i in hat_candidates if i not in open_hat16]
    else:
        open_hat16, hat16 = [], [0, 2, 4, 6, 8, 10, 12, 14]

    if not hat16:
        hat16 = [0, 2, 4, 6, 8, 10, 12, 14]

    swing = float(np.clip(np.median(swing_offsets), 0.0, 0.24)) if len(swing_offsets) >= 8 else 0.0
    if swing < 0.03:
        swing = 0.0

    # Clap vs snare: measure brightness only in the ~70 ms right after the backbeat hits (the centroid of the
    # whole band-passed stem was always ~1.6-2 kHz, so the old test was effectively a coin flip)
    centroids = []
    win_len = int(0.07 * SR)
    for b in range(win_bars):
        for st16 in snare16:
            t_hit = float(rigid_beats[b * 4]) + st16 * step_dur
            i0 = int(t_hit * SR)
            seg = y_drums[i0:i0 + win_len]
            if len(seg) < 512 or float(np.max(np.abs(seg))) < 1e-4:
                continue
            spec = np.abs(np.fft.rfft(seg * np.hanning(len(seg))))
            freqs = np.fft.rfftfreq(len(seg), 1.0 / SR)
            band = freqs >= 150.0
            if float(np.sum(spec[band])) > 1e-9:
                centroids.append(float(np.sum(freqs[band] * spec[band]) / np.sum(spec[band])))
    clap_backbeat = bool(centroids) and float(np.median(centroids)) > 2600.0

    return {
        "Swing": round(swing, 2),
        "Kick16": kick16,
        "Snare16": snare16,
        "Hat16": hat16,
        "OpenHat16": open_hat16,
        "ClapBackbeat": clap_backbeat,
    }



def extract_melodies(y_lead: np.ndarray, beat_times: np.ndarray, genre: str, bpm: int, source: str,
                     debug: bool = False, max_out: int = 4) -> list[dict]:
    """Find up to max_out distinct 2-bar lead phrases (rhythm on a 16th grid + interval shape)."""
    n_bars = (len(beat_times) - 1) // 4
    if n_bars < 4 or float(np.max(np.abs(y_lead))) < 1e-4:
        return []

    # Loudest 16-bar region of the lead stem (the hook / drop melody), keeps pyin fast
    bar_rms = np.zeros(n_bars)
    for b in range(n_bars):
        i0, i1 = int(beat_times[b * 4] * SR), int(beat_times[b * 4 + 4] * SR)
        if i1 > i0:
            bar_rms[b] = float(np.sqrt(np.mean(y_lead[i0:i1] ** 2)))
    win = min(16, n_bars)
    b0 = int(np.argmax([np.mean(bar_rms[s:s + win]) for s in range(0, n_bars - win + 1)]))
    beats = beat_times[b0 * 4:(b0 + win) * 4 + 1]
    t0, t1 = float(beats[0]), float(beats[-1])
    seg = y_lead[int(t0 * SR):int(t1 * SR)]
    if len(seg) < SR:
        return []

    hop = 512
    f0, voiced, _ = librosa.pyin(seg, fmin=110.0, fmax=1050.0, sr=SR, frame_length=2048, hop_length=hop)
    midi = np.where(voiced & np.isfinite(f0), librosa.hz_to_midi(np.nan_to_num(f0, nan=1.0)), np.nan)

    # Light median smoothing of the rounded pitch track
    rounded = np.round(midi)
    sm = rounded.copy()
    for i in range(len(rounded)):
        w = rounded[max(0, i - 2):i + 3]
        w = w[np.isfinite(w)]
        sm[i] = np.median(w) if len(w) >= 3 and np.isfinite(rounded[i]) else rounded[i]

    frame_t = librosa.frames_to_time(np.arange(len(sm)), sr=SR, hop_length=hop) + t0
    rms = librosa.feature.rms(y=seg, frame_length=2048, hop_length=hop)[0]
    rms = np.pad(rms, (0, max(0, len(sm) - len(rms))))[:len(sm)]

    # Segment by pitch: a run of frames on the same (rounded) pitch is one note
    runs = []  # [start_frame, end_frame_exclusive, midi]
    for i, p in enumerate(sm):
        if not np.isfinite(p):
            continue
        if runs and runs[-1][2] == int(p) and runs[-1][1] >= i - 1:
            runs[-1][1] = i + 1
        else:
            runs.append([i, i + 1, int(p)])

    step_sec = 60.0 / max(40, bpm) / 4.0
    min_frames = max(2, int(round(step_sec * 0.55 * SR / hop)))
    # Pitch-tracker blips (shorter than about half a 16th) are absorbed into the previous note
    cleaned = []
    for r in runs:
        if r[1] - r[0] < min_frames and cleaned and r[0] - cleaned[-1][1] <= 2:
            cleaned[-1][1] = r[1]
        elif r[1] - r[0] >= min_frames:
            if cleaned and cleaned[-1][2] == r[2] and r[0] - cleaned[-1][1] <= 2:
                cleaned[-1][1] = r[1]
            else:
                cleaned.append(r)

    # Split repeated notes only where the loudness dips and re-attacks (a real re-articulation)
    notes = []
    for f0_, f1_, m in cleaned:
        cuts = [f0_]
        env = rms[f0_:f1_]
        if len(env) > 2 * min_frames:
            for j in range(min_frames, len(env) - min_frames):
                left = float(np.max(env[max(0, j - min_frames):j]))
                if env[j] < 0.55 * left and env[min(len(env) - 1, j + 2)] > 1.3 * env[j] and j + f0_ - cuts[-1] >= min_frames:
                    cuts.append(f0_ + j)
        cuts.append(f1_)
        for c0, c1 in zip(cuts, cuts[1:]):
            notes.append([float(frame_t[c0]), float(frame_t[min(c1, len(frame_t) - 1)]), m])
    if len(notes) < 4:
        return []

    # Octave-error repair: a single note an octave away from both neighbours is folded back
    for k in range(1, len(notes) - 1):
        a, m, c = notes[k - 1][2], notes[k][2], notes[k + 1][2]
        if abs(m - a) >= 10 and abs(m - c) >= 10:
            notes[k][2] = m - 12 * int(round((m - (a + c) / 2) / 12))

    # Quantise with local beat interpolation (follows any small tempo drift)
    beat_idx = np.arange(len(beats))
    def to16(t):
        return float(np.interp(t, beats, beat_idx)) * 4.0

    q = []
    for st, en, m in notes:
        s16 = int(round(to16(st)))
        e16 = int(round(to16(en)))
        q.append([s16, max(1, e16 - s16), m])

    def phrases_from(first: int) -> list[tuple[float, list, list]]:
        found, seen = [], set()
        for w0 in range(first, win * 16 - 31, 32):
            wn = [n for n in q if w0 <= n[0] < w0 + 32]
            by_start = {}  # one note per start, keep the longer
            for n in wn:
                if n[0] not in by_start or n[1] > by_start[n[0]][1]:
                    by_start[n[0]] = n
            wn = sorted(by_start.values(), key=lambda n: n[0])
            if not (4 <= len(wn) <= 14):
                continue
            slots = []
            for k, n in enumerate(wn):
                s0 = n[0] - w0
                nxt = wn[k + 1][0] - w0 if k + 1 < len(wn) else 32
                slots.append([s0, max(1, min(n[1], nxt - s0, 32 - s0))])
            pitches = [n[2] for n in wn]
            semis = [b - a for a, b in zip(pitches, pitches[1:])]
            if max(pitches) - min(pitches) < 3 or max(abs(x) for x in semis) > 12:
                continue
            if float(np.mean([abs(x) for x in semis])) > 6.0:
                continue  # too jumpy to be a sung/played line (usually pitch-tracking noise)
            sig = (tuple(map(tuple, slots)), tuple(semis))
            if sig in seen:
                continue
            seen.add(sig)
            coverage = sum(x[1] for x in slots) / 32.0
            found.append((coverage + 0.04 * len(slots), slots, semis))
        return found

    def longest(slots, lo, hi) -> int:
        return max((sl[1] for sl in slots if lo <= sl[0] < hi), default=0)

    def cadence_score(found) -> float:
        # Real phrases breathe at the end: the longest note tends to sit late in the second bar
        if not found:
            return -1.0
        return float(np.mean([longest(f[1], 16, 32) - 0.5 * longest(f[1], 0, 16) + 0.6 * f[1][-1][1] for f in found]))

    # The beat tracker's downbeat can be off by a beat or two, so let the phrase window slide by whole beats
    # and keep the offset where phrases "breathe" at the end (light preference for bar-aligned offsets)
    best_sc, candidates = -1e9, []
    for first in range(0, 32, 4):
        found = phrases_from(first)
        if not found:
            continue
        sc = cadence_score(found) + (1.0 if first % 16 == 0 else 0.5 if first % 8 == 0 else 0.0)
        if sc > best_sc:
            best_sc, candidates = sc, found
    out = []

    candidates.sort(key=lambda c: c[0], reverse=True)
    for i, (_, slots, semis) in enumerate(candidates[:max_out]):
        out.append({
            "Id": f"mel_{slugify(genre)}_{slugify(Path(source).stem)}_{i}",
            "Genre": genre,
            "Bpm": bpm,
            "Slots": slots,
            "Semis": semis,
            "Source": source,
        })
    if debug:
        print(f"  [debug] melody region bars {b0}..{b0 + win - 1}: {len(notes)} notes, {len(candidates)} usable phrases")
        for m in out:
            print(f"  [debug]   {m['Slots']} {m['Semis']}")
    return out

def process_track(audio_path: Path, genre: str, use_demucs: bool, cache_dir: Path, debug: bool = False,
                  source: str = "") -> tuple[dict | None, dict | None, list[dict]]:
    print(f"Processing [{genre}] {source or audio_path.name}...")
    y_full, _ = librosa.load(str(audio_path), sr=SR, mono=True)
    if len(y_full) < SR * 8:
        print("  Skipped: track shorter than 8 seconds.")
        return None, None, []

    stems = separate_with_demucs(audio_path, cache_dir) if use_demucs else None
    if stems:
        y_drums, _ = librosa.load(str(stems["drums"]), sr=SR, mono=True)
        y_bass, _ = librosa.load(str(stems["bass"]), sr=SR, mono=True)
        y_other, _ = librosa.load(str(stems["other"]), sr=SR, mono=True)
        y_vocals, _ = librosa.load(str(stems["vocals"]), sr=SR, mono=True)
        y_harm = y_other + y_bass * 0.6
        # Lead line: vocals if the song has them, otherwise the "other" stem (synth leads, chops, plucks)
        voc_rms = float(np.sqrt(np.mean(y_vocals ** 2)))
        oth_rms = float(np.sqrt(np.mean(y_other ** 2)))
        y_lead = y_vocals if voc_rms > 0.25 * oth_rms else y_other
    else:
        y_harm, y_drums = librosa.effects.hpss(y_full)
        y_bass = y_harm
        # Without stems the harmonic part also holds pads and bass; band-limit it to the lead register
        y_lead = bandpass(y_harm, 180, 2500)

    bpm, beat_times = estimate_beats_and_downbeat(y_full, y_drums, genre)
    if len(beat_times) < 16:
        print("  Skipped: could not lock onto a steady beat grid.")
        return None, None, []

    key_name, chords, conf = extract_chords(y_harm, y_bass, beat_times)
    # genre must be passed so the half-time / dembow phase correction actually runs
    drums = extract_drums(y_drums, beat_times, genre=genre, debug=debug)
    melodies = extract_melodies(y_lead, beat_times, genre, bpm, source or audio_path.name, debug=debug)

    base_id = f"harv_{slugify(genre)}_{slugify(audio_path.stem)}"
    pretty_name = f"{audio_path.stem[:22]} ({genre})"

    preset = None
    if chords and conf >= 0.45:
        preset = {
            "Id": base_id,
            "Chords": chords,
            "Genres": [genre],
            "Source": source or f"{genre}/{audio_path.name}",
            "KeyMajor": key_name,
            "Bpm": bpm,
            "Confidence": conf,
        }

    groove = None
    if drums and genre.lower() not in {"classical", "piano"}:
        groove = {
            "Id": base_id,
            "Name": pretty_name,
            "Adventurous": False,
            **drums,
            "TempoBand": tempo_band_for(bpm),
            "Genre": genre,
            "Bpm": bpm,
        }

    print(f"  -> {bpm} BPM | Rel.Major: {key_name} | Chords ({conf:.2f}): {' - '.join(chords)}")
    if groove:
        print(f"  -> Kick: {groove['Kick16']} | Snare: {groove['Snare16']} | Swing: {groove['Swing']} | Clap: {groove['ClapBackbeat']}")
    print(f"  -> Melody phrases: {len(melodies)}")
    return preset, groove, melodies


def default_output(script_dir: Path) -> Path:
    samples = script_dir / "Assets" / "PracticeSamples"
    return samples / "harvested_patterns.json" if samples.is_dir() else script_dir / "harvested_patterns.json"


def main() -> None:
    script_dir = Path(__file__).resolve().parent
    parser = argparse.ArgumentParser(description="Harvest chords, drum grooves and melodies from refs/<genre>/ folders.")
    parser.add_argument("input_dir", type=Path, nargs="?", default=None,
                        help="Root folder containing <genre>/... audio (default: refs/ next to this script)")
    parser.add_argument("-o", "--output", type=Path, default=None,
                        help="Output JSON (default: Assets/PracticeSamples/harvested_patterns.json)")
    parser.add_argument("--demucs", action="store_true", help="Use Demucs stem separation (much cleaner results)")
    parser.add_argument("--cache", type=Path, default=None, help="Stem + result cache folder (default: refs/.stem_cache)")
    parser.add_argument("--force", action="store_true", help="Ignore the result cache and re-analyse every song")
    parser.add_argument("--no-melody", action="store_true", help="Skip melody extraction (faster)")
    parser.add_argument("--debug", action="store_true", help="Print per-step debug scores and full error tracebacks")
    args = parser.parse_args()

    input_dir = args.input_dir
    if input_dir is None:
        input_dir = script_dir / "refs"
        if not input_dir.is_dir() and (Path.cwd() / "refs").is_dir():
            input_dir = Path.cwd() / "refs"
    input_dir = input_dir.resolve()
    output = (args.output or default_output(script_dir)).resolve()
    cache_root = (args.cache or (input_dir / ".stem_cache")).resolve()

    if not input_dir.is_dir():
        print(f"Input folder not found: {input_dir}\nCreate refs/<genre>/ folders (e.g. refs/riddim_liquid) and add songs.")
        return

    files = sorted(p for p in input_dir.rglob("*")
                   if p.is_file() and p.suffix.lower() in AUDIO_EXTS and cache_root not in p.parents
                   and not any(part.startswith(".") for part in p.relative_to(input_dir).parts))
    if not files:
        print(f"No audio files found in {input_dir}")
        return

    result_cache_path = cache_root / "results.json"
    try:
        result_cache = json.loads(result_cache_path.read_text()) if result_cache_path.exists() and not args.force else {}
    except Exception:
        result_cache = {}

    presets, grooves, melodies = [], [], []
    seen_chords: set[tuple[str, tuple[str, ...]]] = set()
    used_ids: set[tuple[str, str]] = set()
    fresh = 0

    def unique_id(base: str, kind: str) -> str:
        # Slugs are truncated, so two long song names can collide; keep every Id unique within its list
        uid, n = base, 2
        while (kind, uid) in used_ids:
            uid, n = f"{base}_{n}", n + 1
        used_ids.add((kind, uid))
        return uid

    for path in files:
        rel = path.relative_to(input_dir)
        # Genre is the top-level folder (refs/bass_house/live/x.mp3 -> bass_house); loose files count as pop
        genre = rel.parts[0] if len(rel.parts) > 1 else "pop"
        source = rel.as_posix()
        st = path.stat()
        key = f"{source}|{int(st.st_mtime)}|{st.st_size}|v{SCRIPT_VERSION}|{'demucs' if args.demucs else 'hpss'}|{'nomel' if args.no_melody else 'mel'}"
        try:
            if key in result_cache:
                cached = result_cache[key]
                preset, groove, mels = cached.get("preset"), cached.get("groove"), cached.get("melodies", [])
                print(f"Cached  [{genre}] {source}")
            else:
                preset, groove, mels = process_track(path, genre, args.demucs, cache_root / slugify(genre),
                                                     args.debug, source)
                if args.no_melody:
                    mels = []
                result_cache[key] = {"preset": preset, "groove": groove, "melodies": mels}
                fresh += 1

            if preset:
                sig = (genre.lower(), tuple(preset["Chords"]))
                if sig not in seen_chords:
                    seen_chords.add(sig)
                    presets.append({**preset, "Id": unique_id(preset["Id"], "p")})
            if groove:
                grooves.append({**groove, "Id": unique_id(groove["Id"], "g")})
            for m in mels or []:
                melodies.append({**m, "Id": unique_id(m["Id"], "m")})
        except KeyboardInterrupt:
            raise
        except Exception as ex:
            print(f"  Error on {source}: {ex}")
            if args.debug:
                traceback.print_exc()

    # Drop cache entries for files that no longer exist
    live_sources = {p.relative_to(input_dir).as_posix() for p in files}
    result_cache = {k: v for k, v in result_cache.items() if k.split("|", 1)[0] in live_sources}
    cache_root.mkdir(parents=True, exist_ok=True)
    result_cache_path.write_text(json.dumps(result_cache))

    presets.sort(key=lambda p: p["Confidence"], reverse=True)
    payload = {"presets": presets, "grooves": grooves, "melodies": melodies}
    output.parent.mkdir(parents=True, exist_ok=True)
    output.write_text(json.dumps(payload, indent=2))
    print(f"\nAnalysed {fresh} new file(s), {len(files) - fresh} from cache.")
    print(f"Saved {len(presets)} chord presets, {len(grooves)} drum grooves and {len(melodies)} melody phrases -> {output}")


if __name__ == "__main__":
    main()