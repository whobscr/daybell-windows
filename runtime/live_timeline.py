"""Timestamp-based live speaker attribution helpers.

All intervals use seconds from the beginning of one live capture session.
"""
from __future__ import annotations

from dataclasses import dataclass


@dataclass(frozen=True)
class SpeakerAttribution:
    speaker_id: str
    label: str
    overlap_ratio: float
    confidence: float


class SpeakerTurnIndex:
    """Small rolling index of timestamped DIART turns.

    DIART emits overlapping windows, so duplicate turns are coalesced before
    matching. Ambiguous or weak overlaps deliberately remain unattributed.
    """

    def __init__(self, max_turns: int = 2048, merge_gap_seconds: float = 0.15):
        self._turns: list[dict] = []
        self._max_turns = max(1, int(max_turns))
        self._merge_gap = max(0.0, float(merge_gap_seconds))

    def add(self, updates: list[dict]) -> None:
        for item in updates:
            speaker_id = str(item.get("speaker_id") or "")
            label = str(item.get("label") or "")
            if not speaker_id or not label or item.get("error"):
                continue
            try:
                start = max(0.0, float(item["start_seconds"]))
                end = float(item["end_seconds"])
            except (KeyError, TypeError, ValueError):
                continue
            if end <= start:
                continue
            merged = False
            for turn in reversed(self._turns):
                if turn["speaker_id"] != speaker_id:
                    continue
                if start <= turn["end_seconds"] + self._merge_gap and end >= turn["start_seconds"] - self._merge_gap:
                    turn["start_seconds"] = min(turn["start_seconds"], start)
                    turn["end_seconds"] = max(turn["end_seconds"], end)
                    turn["label"] = label
                    merged = True
                    break
            if not merged:
                self._turns.append({"speaker_id": speaker_id, "label": label,
                                    "start_seconds": start, "end_seconds": end})
        self._turns.sort(key=lambda turn: (turn["start_seconds"], turn["end_seconds"]))
        if len(self._turns) > self._max_turns:
            self._turns = self._turns[-self._max_turns:]

    def attribute(self, start_seconds: float, end_seconds: float,
                  minimum_overlap: float = 0.5, ambiguity_margin: float = 0.15) -> SpeakerAttribution | None:
        start = max(0.0, float(start_seconds))
        end = float(end_seconds)
        duration = end - start
        if duration <= 0:
            return None
        overlap_by_speaker: dict[str, float] = {}
        labels: dict[str, str] = {}
        intervals: dict[str, list[tuple[float, float]]] = {}
        for turn in self._turns:
            left = max(start, turn["start_seconds"])
            right = min(end, turn["end_seconds"])
            if right <= left:
                continue
            speaker = turn["speaker_id"]
            intervals.setdefault(speaker, []).append((left, right))
            labels[speaker] = turn["label"]
        for speaker, spans in intervals.items():
            spans.sort()
            covered = 0.0
            current_start, current_end = spans[0]
            for left, right in spans[1:]:
                if left <= current_end:
                    current_end = max(current_end, right)
                else:
                    covered += current_end - current_start
                    current_start, current_end = left, right
            covered += current_end - current_start
            overlap_by_speaker[speaker] = min(duration, covered)
        ranked = sorted(overlap_by_speaker.items(), key=lambda item: item[1], reverse=True)
        if not ranked:
            return None
        best_id, best_overlap = ranked[0]
        ratio = best_overlap / duration
        second_ratio = ranked[1][1] / duration if len(ranked) > 1 else 0.0
        if ratio < minimum_overlap or ratio - second_ratio < ambiguity_margin:
            return None
        return SpeakerAttribution(best_id, labels[best_id], ratio, ratio - second_ratio)
