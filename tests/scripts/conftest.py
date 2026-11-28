"""Shared helpers for the tests/scripts suites (JF-972).

The synthetic-model test builder lived as five per-file copies (the
subsumption and selection model builders, the foundation and tokens
write helpers, and the carriers fused builder); all five now delegate
to the three plain functions below, keeping each file's local call
names. No helper reaches the network, SMAPI or the ask CLI: the only
side effect is writing the model JSON into a caller-supplied directory.
"""

import json
import sys
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
SCRIPTS_DIR = REPO / "scripts"
if str(SCRIPTS_DIR) not in sys.path:
    sys.path.insert(0, str(SCRIPTS_DIR))

from nlu_static.effective_model import build_effective_model  # noqa: E402


def build_synthetic_language_model(intents, types=None, invocation="test") -> dict:
    """A bare languageModel with the given intents and type blocks.

    Intents are pre-built dicts; types maps name -> list of plain string
    values. The invocation parameter covers selection's named-invocation
    variants; every other former copy fixed it to "test".
    """
    return {
        "invocationName": invocation,
        "intents": intents,
        "types": [
            {"name": name, "values": [{"name": {"value": value}} for value in values]}
            for name, values in (types or {}).items()
        ],
    }


def write_synthetic_model(models_dir, locale, model) -> Path:
    """Write one synthetic bare languageModel document for a locale."""
    path = models_dir / f"model_{locale}.json"
    path.write_text(json.dumps(model, ensure_ascii=False), encoding="utf-8")
    return path


def write_and_build_synthetic_model(models_dir, locale, model):
    """Write one synthetic model and build its effective model."""
    write_synthetic_model(models_dir, locale, model)
    return build_effective_model(locale, models_dir=models_dir)
