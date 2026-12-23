"""Closed-caption-style SRT for a recording with faster-whisper (the plugin's AI captions).

Lines are built from word timings, broadcast style: at most two lines of 42 characters,
up to 6 s on screen, one sentence a caption, split at pauses too.

  caption_srt.py AUDIO.wav OUT.srt [--model M] [--language xx|auto] [--edl BREAKS.edl] [--threads N]
                [--engine URL]
  caption_srt.py --download MODEL

--engine: a caption engine (BroadcastHub's caption_engine.py: Whisper on an Intel Arc) writes
the speech, in pieces of up to 20 s that live captions can go between; this machine's model
writes any piece the engine doesn't answer for.

AUDIO is 16 kHz mono 16-bit (the plugin makes it with ffmpeg). Commercial breaks in the .edl
are silenced first, so the voice detector skips them and they cost no time.
Prints "LANGUAGE xx", "PROGRESS done total" and "DONE captions words" lines for the plugin.
Written by the Comskip Commercial Segments plugin; it overwrites this file on each install.
"""
import argparse
import os
import sys
import time
import wave

LINE = 42          # characters a line
MAX_CUE = 6.0      # seconds a caption stays up at most
GAP = 0.7          # a pause this long starts a new caption
MIN_CUE = 1.0      # shortest time a caption stays up (if the next allows)
RATE = 16000
# Whisper (large-v3-turbo especially) drops into stretches of no punctuation and no capitals;
# a punctuated start keeps it writing sentences (Get Jiro! pilot: 82 of 208 captions had none).
PROMPT = "Hello, everyone. Welcome back! Did you see it? Yes, I did."
# Ends no sentence.
ABBREVIATIONS = {"mr.", "mrs.", "ms.", "dr.", "st.", "jr.", "sr.", "vs.", "etc.", "lt.", "sgt.", "capt.", "prof."}


def ts(t):
    ms = int(round(t * 1000))
    h, ms = divmod(ms, 3600000)
    m, ms = divmod(ms, 60000)
    s, ms = divmod(ms, 1000)
    return f"{h:02}:{m:02}:{s:02},{ms:03}"


def wrap(text):
    """Two balanced lines when it doesn't fit one."""
    if len(text) <= LINE:
        return text
    words = text.split()
    best = None
    for i in range(1, len(words)):
        a, b = " ".join(words[:i]), " ".join(words[i:])
        if len(a) <= LINE and len(b) <= LINE:
            score = abs(len(a) - len(b))
            if best is None or score < best[0]:
                best = (score, a + "\n" + b)
    return best[1] if best else text


def captions(words):
    """Group words (start, end, text) into captions."""
    cue = []
    for w in words:
        if cue:
            text = " ".join(x[2] for x in cue + [w])
            too_long = len(text) > 2 * LINE - 4
            too_slow = w[1] - cue[0][0] > MAX_CUE
            pause = w[0] - cue[-1][1] > GAP
            # One sentence a caption: in dialogue the next sentence is often another speaker's.
            last = cue[-1][2]
            sentence = last[-1:] in ".?!" and last.lower() not in ABBREVIATIONS
            if too_long or too_slow or pause or sentence:
                yield cue
                cue = []
        cue.append(w)
    if cue:
        yield cue


# Tuned on 200 s of CNN (2026-12-23): the same voice scored 0.66-0.89 over 3 s or more and
# 0.5-0.6 over a second or two; another voice 0.06-0.28, but 0.39-0.48 in fast ad cuts.
SPEAKER_MIN = 0.6   # seconds of speech needed to judge a voice
SPEAKER_SAME = 0.5  # voice likeness (cosine) below this: another speaker
SPEAKER_MODEL_URL = ("https://github.com/k2-fsa/sherpa-onnx/releases/download/"
                     "speaker-recongition-models/3dspeaker_speech_eres2net_sv_en_voxceleb_16k.onnx")


def mark_speakers(cues, samples, model, threshold, threads):
    """Dialogue dashes, broadcast style: a caption starting a new speaker's sentence gets
    "- ", and two short lines of different speakers close together share one caption.
    Voices are told apart (not named) by a speaker-embedding model through sherpa-onnx;
    each sentence long enough to judge is compared with the last one that was."""
    import numpy as np
    import sherpa_onnx

    ext = sherpa_onnx.SpeakerEmbeddingExtractor(
        sherpa_onnx.SpeakerEmbeddingExtractorConfig(model=model, num_threads=max(1, threads)))

    def voice(a, b):
        st = ext.create_stream()
        st.accept_waveform(RATE, samples[int(a * RATE):int(b * RATE)])
        st.input_finished()
        if not ext.is_ready(st):
            return None
        e = np.array(ext.compute(st))
        n = np.linalg.norm(e)
        return e / n if n else None

    # Which captions start a sentence (a caption cut by length or a pause continues one).
    # ("beef." "is still very high": one sentence Whisper cut, so not after a lowercase start.)
    starts = [(i == 0 or cues[i - 1][2].rstrip()[-1:] in ".?!") and not cues[i][2][:1].islower()
              for i in range(len(cues))]
    changed = [False] * len(cues)
    last = None
    for i, (a, b, _) in enumerate(cues):
        if b - a < SPEAKER_MIN:
            continue
        e = voice(a, b)
        if e is None:
            continue
        if last is not None and starts[i] and float(e @ last) < threshold:
            changed[i] = True
        last = e

    out = []
    i = 0
    while i < len(cues):
        a, b, t = cues[i]
        if (i + 1 < len(cues) and changed[i + 1] and starts[i]
                and len(t) <= LINE - 2 and len(cues[i + 1][2]) <= LINE - 2
                and cues[i + 1][0] - b < 1.0):
            out.append([a, cues[i + 1][1], f"- {t}\n- {cues[i + 1][2]}", True])
            i += 2
            continue
        out.append([a, b, ("- " + t) if changed[i] else t, False])
        i += 1
    return out


def read_edl(path):
    breaks = []
    if not path:
        return breaks
    with open(path, encoding="utf-8", errors="replace") as f:
        for line in f:
            parts = line.split()
            if len(parts) >= 2:
                try:
                    breaks.append((float(parts[0]), float(parts[1])))
                except ValueError:
                    pass
    return breaks


ENGINE_PIECE = 20.0   # seconds of speech sent to the engine at once (live pieces go between)


def speech_pieces(samples):
    """Spans of speech, joined into pieces of at most ENGINE_PIECE seconds, cut at pauses."""
    from faster_whisper.vad import VadOptions, get_speech_timestamps

    longest = int(ENGINE_PIECE * RATE)
    pieces = []
    for sp in get_speech_timestamps(samples, VadOptions(min_silence_duration_ms=500)):
        s, e = sp["start"], sp["end"]
        while e - s > longest:          # one long stretch of talk: cut it every 20 s
            pieces.append([s, s + longest])
            s += longest
        if pieces and e - pieces[-1][0] <= longest and s - pieces[-1][1] < 5 * RATE:
            pieces[-1][1] = e
        else:
            pieces.append([s, e])
    return pieces


def engine_words(url, samples, language, total, model, options):
    """The speech written by the caption engine, piece by piece; a piece it doesn't answer
    for is written here."""
    import json
    import urllib.parse
    import urllib.request

    import numpy as np

    base = url.rstrip("/") + "/transcribe?" + urllib.parse.urlencode(
        {"priority": "offline", "beams": 5, "language": language or "auto", "hotwords": PROMPT})
    words = []
    said_language = False
    failures = 0
    last = 0.0
    pieces = speech_pieces(samples)
    for s, e in pieces:
        piece = samples[s:e]
        offset = s / RATE
        if len(piece) < RATE // 5:
            continue
        res = None
        if failures < 3:
            try:
                body = (np.clip(piece, -1, 1) * 32767).astype(np.int16).tobytes()
                req = urllib.request.Request(base, data=body, headers={"Content-Type": "application/octet-stream"})
                with urllib.request.urlopen(req, timeout=300) as r:
                    res = json.load(r)
                failures = 0
            except Exception as exc:
                failures += 1
                print(f"ENGINE {exc}", file=sys.stderr, flush=True)
        if res is not None:
            if not said_language:
                print(f"LANGUAGE {res.get('language') or language or 'en'}", flush=True)
                said_language = True
            got = [[offset + w[0], offset + w[1], w[2]] for w in res.get("words", [])]
            # Whisper marks a piece's cut ends with "...": not said, so dropped.
            if got:
                lead = got[0][2][:1] if got[0][2][:1].isspace() else ""
                got[0][2] = lead + got[0][2].strip().lstrip(".")
                if got[-1][2].endswith("..."):
                    got[-1][2] = got[-1][2].rstrip(".")
            words += [tuple(w) for w in got if w[2].strip()]
        else:
            # The engine is gone: this machine's model writes the piece.
            segments, info = model().transcribe(piece, vad_filter=False, **options())
            if not said_language:
                print(f"LANGUAGE {info.language}", flush=True)
                said_language = True
            for seg in segments:
                words += [(offset + w.start, offset + w.end, w.word) for w in seg.words or []]
        if e / RATE - last >= 30:
            last = e / RATE
            print(f"PROGRESS {last:.0f} {total:.0f}", flush=True)
    print(f"ENGINE {len(pieces)} pieces", file=sys.stderr, flush=True)
    return words


def main():
    p = argparse.ArgumentParser()
    p.add_argument("audio", nargs="?")
    p.add_argument("out", nargs="?")
    p.add_argument("--model", default="large-v3-turbo")
    p.add_argument("--language", default="en")
    p.add_argument("--edl")
    p.add_argument("--threads", type=int, default=8)
    p.add_argument("--download")
    p.add_argument("--speakers", help="speaker-embedding model (.onnx): dashes at speaker changes")
    p.add_argument("--download-speakers", metavar="PATH", help="fetch the speaker-embedding model to PATH")
    p.add_argument("--speaker-threshold", type=float, default=SPEAKER_SAME)
    p.add_argument("--engine", help="caption engine address, e.g. http://127.0.0.1:6503")
    a = p.parse_args()

    if a.download_speakers:
        import urllib.request
        os.makedirs(os.path.dirname(a.download_speakers) or ".", exist_ok=True)
        tmp = a.download_speakers + ".tmp"
        urllib.request.urlretrieve(SPEAKER_MODEL_URL, tmp)
        os.replace(tmp, a.download_speakers)
        print(f"DOWNLOADED {a.download_speakers}", flush=True)
        return

    from faster_whisper import WhisperModel

    if a.download:
        WhisperModel(a.download, device="cpu", compute_type="int8", cpu_threads=1)
        print(f"DOWNLOADED {a.download}", flush=True)
        return
    if not a.audio or not a.out:
        p.error("AUDIO and OUT are needed")

    import numpy as np

    t0 = time.time()
    with wave.open(a.audio) as w:
        samples = np.frombuffer(w.readframes(w.getnframes()), dtype=np.int16).astype(np.float32) / 32768.0
    breaks = read_edl(a.edl)
    for b0, b1 in breaks:
        samples[max(0, int(b0 * RATE)):max(0, int(b1 * RATE))] = 0.0
    total = len(samples) / RATE

    language = None if a.language in ("", "auto") else a.language
    local = {}

    def model():
        if "m" not in local:
            local["m"] = WhisperModel(a.model, device="cpu", compute_type="int8", cpu_threads=max(1, a.threads))
        return local["m"]

    def options(**more):
        return dict(
            language=language,
            beam_size=5,
            word_timestamps=True,
            condition_on_previous_text=False,
            # As hotwords, not initial_prompt: an initial prompt only reaches the first 30 s
            # window when condition_on_previous_text is off; hotwords reach every window.
            hotwords=PROMPT,
            **more,
        )

    raw = []   # (start, end, word as Whisper gave it: a leading space starts a word)
    if a.engine:
        raw = engine_words(a.engine, samples, language, total, model, options)
    else:
        segments, info = model().transcribe(samples, vad_filter=True, vad_parameters={"min_silence_duration_ms": 500}, **options())
        print(f"LANGUAGE {info.language}", flush=True)
        last = 0.0
        for seg in segments:
            raw += [(w.start, w.end, w.word) for w in seg.words or []]
            if seg.end - last >= 30:
                last = seg.end
                print(f"PROGRESS {seg.end:.0f} {total:.0f}", flush=True)

    words = []
    for start, end, word in raw:
        t = word.strip()
        if t and not any(b0 <= start < b1 for b0, b1 in breaks):
            if words and not word[:1].isspace() and start - words[-1][1] < 0.3:
                # A piece of the word before ("three" "-ring"): no space between them.
                words[-1] = (words[-1][0], end, words[-1][2] + t)
            elif words and t.startswith("...") and words[-1][2].endswith("..."):
                # "your..." "...patience": a pause in one sentence, not two sentences.
                words[-1] = (words[-1][0], words[-1][1], words[-1][2].rstrip("."))
                words.append((start, end, t.lstrip(".")))
            else:
                words.append((start, end, t))

    cues = [[c[0][0], c[-1][1], " ".join(x[2] for x in c)] for c in captions(words)]
    if a.speakers:
        try:
            import sherpa_onnx  # noqa: F401
            if not os.path.isfile(a.speakers):
                raise FileNotFoundError(a.speakers)
        except Exception as e:  # captions without dashes rather than none
            print(f"SPEAKERS unavailable: {e}", flush=True)
            a.speakers = None
    if a.speakers:
        cues = [[s, e, t if pair else wrap(t)] for s, e, t, pair in
                mark_speakers(cues, samples, a.speakers, a.speaker_threshold, a.threads)]
        print(f"SPEAKERS {sum(1 for c in cues if c[2].startswith('- '))}", flush=True)
    else:
        cues = [[s, e, wrap(t)] for s, e, t in cues]
    # Hold short captions a little longer, never over the next one.
    for i, c in enumerate(cues):
        nxt = cues[i + 1][0] if i + 1 < len(cues) else c[1] + MIN_CUE
        if c[1] - c[0] < MIN_CUE:
            c[1] = max(c[1], min(c[0] + MIN_CUE, nxt - 0.05))

    with open(a.out, "w", encoding="utf-8") as f:
        for i, (s, e, text) in enumerate(cues, 1):
            f.write(f"{i}\n{ts(s)} --> {ts(e)}\n{text}\n\n")
    took = time.time() - t0
    print(f"DONE {len(cues)} {len(words)} {took:.0f}", flush=True)


if __name__ == "__main__":
    try:
        main()
    except KeyboardInterrupt:
        sys.exit(130)
