"""Model sources for the lab: load an external model file, build from the
repo's YAML templates in memory, and shape the SMAPI deploy payload.

The committed model_*.json files are NEVER written here: the template path
runs the generator's build_model/serialize_model in memory only; only the
generator's own main() writes files, and nothing in this module calls it.
"""
import copy
import hashlib
import json
from pathlib import Path

import generate_interaction_model


def _validated_intents(wrapper: dict, source: str) -> dict:
    """Demand an intents LIST of mappings inside the wrapper's languageModel.

    A languageModel without a usable intents list (missing key, non-list,
    non-mapping entries) used to crash prepare_payload's roster
    comprehension with KeyError/TypeError, which is neither ValueError nor
    RunRefused, so it escaped the CLI as the raw-traceback class JF-935
    exists to kill (review round 2026-11-24); validate_single_model runs
    only AFTER prepare_payload returns, so the guard must live here. What
    stays downstream: per-intent content (names, samples, slot shapes)."""
    language_model = wrapper["interactionModel"]["languageModel"]
    intents = language_model.get("intents")
    if not isinstance(intents, list) or not all(isinstance(i, dict) for i in intents):
        raise ValueError(
            f"{source}: interactionModel.languageModel.intents is "
            f"{type(intents).__name__}, expected a list of intent mappings; "
            "not a model the lab can deploy"
        )
    return wrapper


def _unwrap_or_raise(model: dict, source: str) -> dict:
    """The ONE two-shape discriminator (SMAPI wrapper vs bare languageModel);
    both load_model_file and prepare_payload ride it, so a shape the lab
    cannot deploy refuses here with ValueError and the CLI converts it into
    RunRefused. JF-935: the check used to be key presence only, so
    {"interactionModel": "oops"} passed and crashed prepare_payload with
    TypeError at payload["interactionModel"]["languageModel"] instead; the
    wrapper branch now also demands a languageModel dict INSIDE the wrapper
    (same crash line, reached via {"interactionModel": {}} and
    {"interactionModel": {"languageModel": 5}}), an intents list of
    mappings inside the languageModel (review round), and a bare
    languageModel never smuggles a stray non-dict interactionModel sibling
    into the payload (the both-keys shape refuses; wrapping the whole bare
    doc stays correct for committed models, whose dialog belongs INSIDE
    the wrapper). Shape only beyond these: per-intent content belongs to
    validate_single_model downstream."""
    if isinstance(model, dict) and isinstance(model.get("interactionModel"), dict):
        inner = model["interactionModel"].get("languageModel")
        if not isinstance(inner, dict):
            # Same crash class one step deeper: prepare_payload indexes
            # ["interactionModel"]["languageModel"], so a wrapper without a
            # languageModel dict crashed there instead of refusing (JF-935).
            raise ValueError(
                f"{source}: the wrapper's interactionModel.languageModel is "
                f"{type(inner).__name__}, expected a dict; "
                "not a model the lab can deploy"
            )
        return _validated_intents(copy.deepcopy(model), source)
    if (isinstance(model, dict) and "interactionModel" not in model
            and isinstance(model.get("languageModel"), dict)):
        return _validated_intents({"interactionModel": copy.deepcopy(model)}, source)
    if isinstance(model, dict) and ("interactionModel" in model or "languageModel" in model):
        key = "interactionModel" if "interactionModel" in model else "languageModel"
        raise ValueError(
            f"{source}: {key} is {type(model[key]).__name__}, expected a dict; "
            "not a model the lab can deploy"
        )
    raise ValueError(
        f"{source}: neither an interactionModel wrapper nor a languageModel "
        "dict; not a model the lab can deploy"
    )


def load_model_file(path) -> dict:
    """Load an external model file, normalizing to the SMAPI wrapper shape.

    Accepts both the {"interactionModel": ...} payload SMAPI consumes and a
    bare build_model dict ({"languageModel": ...}); the return is always
    the wrapper. Raises ValueError on anything else, including a wrapper
    whose interactionModel value is not a dict (JF-935).
    """
    data = json.loads(Path(path).read_text(encoding="utf-8"))
    return _unwrap_or_raise(data, str(path))


def build_from_template(locale: str) -> dict:
    """Build the locale's interaction model IN MEMORY from its YAML template.

    Feeds the generator's build_model with load_template_config's parsed
    template (never main(), which writes files). serialize_model runs once
    on the result so a model the committed masters' serializer cannot
    render fails HERE, at build time, instead of at deploy time; the string
    is discarded. Returns the bare build_model dict ({"languageModel":
    ...}); prepare_payload normalizes it.
    """
    config = generate_interaction_model.load_template_config(locale)
    model = generate_interaction_model.build_model(config, locale=locale)
    generate_interaction_model.serialize_model(model)
    return model


def prepare_payload(model: dict, lab_invocation_name: str) -> tuple[dict, str, list]:
    """Shape the SMAPI deploy payload with the LAB invocation name.

    Accepts either shape (bare build_model dict or the interactionModel
    wrapper) and deep-copies before mutating, so the caller's dict keeps
    its own invocation name and nested intents. Returns
    (payload, sha256, intent_roster): the payload in the SMAPI wrapper
    shape with languageModel.invocationName set to the lab name (never the
    source's), the sha256 hex digest over the canonical serialized payload
    (json.dumps sort_keys=True, ensure_ascii=False, UTF-8), and one roster
    entry per intent in languageModel.intents order carrying its first
    sample (None when the intent has none).
    """
    payload = _unwrap_or_raise(model, "model argument")
    language_model = payload["interactionModel"]["languageModel"]
    language_model["invocationName"] = lab_invocation_name

    canonical = json.dumps(payload, sort_keys=True, ensure_ascii=False)
    sha256 = hashlib.sha256(canonical.encode("utf-8")).hexdigest()

    intent_roster = [
        {"intent": i["name"], "sample": i["samples"][0] if i.get("samples") else None}
        for i in language_model["intents"]
    ]
    return payload, sha256, intent_roster


def inject_catalog_snapshot(model: dict, snapshot_path: str, locale: str) -> tuple[dict, dict]:
    """JF-1030: inject a catalog snapshot as STATIC values of the locale's
    catalog-backed slot types, in place, before the deploy.

    The ONE injection path: the snapshot file is validated with the
    nlu_static machinery (validate_snapshot / resolve_locale_table), then
    every declared catalog-backed type the snapshot names for the locale
    has its values array replaced by the snapshot entries (canonical value
    plus synonyms). Types the snapshot names but the model does not declare
    are listed in the info block, never silently dropped.

    LIMIT, stated wherever the injection is reported: static values are NOT
    the wired-catalog mechanism (JF-684: catalog types gate intent
    selection); the injection narrows the lab-vs-live vocabulary gap and
    does not close it.

    Returns (model, info): the same model dict mutated in place and an info
    block the run file records verbatim (run.catalog_snapshot).
    """
    from nlu_static.effective_model import (
        CATALOG_TYPE_NAMES,
        resolve_locale_table,
        validate_snapshot,
    )

    snapshot = json.loads(Path(snapshot_path).read_text(encoding="utf-8"))
    validate_snapshot(snapshot, context=str(snapshot_path))
    table = resolve_locale_table(snapshot, locale)
    language_model = model.get("languageModel") or (
        (model.get("interactionModel") or {}).get("languageModel"))
    if language_model is None:
        raise ValueError(
            f"{snapshot_path}: inject_catalog_snapshot received a model without "
            "a languageModel")
    info: dict = {
        "mode": "static-values",
        "path": str(snapshot_path),
        "locale": locale,
        "types": {},
        "ignored_types": [],
        "limit": ("static values are not the wired-catalog mechanism (JF-684: "
                  "catalog types gate intent selection); this narrows the "
                  "lab-vs-live vocabulary gap and does not close it"),
    }
    if table is None:
        info["note"] = (f"snapshot has no entry for locale {locale} and no '*' "
                        "fallback; committed values kept")
        return model, info
    declared: dict[str, dict] = {}
    for type_spec in language_model.get("types", []):
        # a type entry without a usable name key is the JF-935 raw-traceback
        # class: refuse cleanly here, before the CLI's refusal conversion.
        name = type_spec.get("name") if isinstance(type_spec, dict) else None
        if not isinstance(name, str) or not name:
            raise ValueError(
                "model types array carries an entry without a string 'name'; "
                "refusing to inject a snapshot into a malformed model")
        declared[name] = type_spec
    for type_name in sorted(table):
        entries = table[type_name]
        if type_name not in CATALOG_TYPE_NAMES:
            info["ignored_types"].append(type_name)
            continue
        type_spec = declared.get(type_name)
        if type_spec is None:
            info["ignored_types"].append(type_name)
            continue
        values = []
        for entry in entries:
            canonical = entry.get("value")
            if not canonical:
                continue
            # Alexa's documented 140-character hard limit on slot values and
            # synonyms (the CLAUDE.md Key Gotchas rule; the plugin's own
            # value paths cap via SlotValueHelper.Truncate). The plugin
            # export already truncates, but this tool accepts any snapshot
            # file: refuse here so a bad entry never reaches a deploy.
            overlong = [text for text in (canonical, *(entry.get("synonyms") or []))
                        if len(text) > 140]
            if overlong:
                raise ValueError(
                    f"snapshot entry for {type_name} exceeds Alexa's 140-char "
                    f"slot value limit ({overlong[0][:40]!r}... is "
                    f"{len(overlong[0])} chars); refusing to inject")
            value_spec: dict = {"name": {"value": canonical}}
            synonyms = entry.get("synonyms") or []
            if synonyms:
                value_spec["name"]["synonyms"] = list(synonyms)
            values.append(value_spec)
        if not values:
            # an empty replacement list would wipe the type's vocabulary,
            # the exact outcome the snapshot format forbids (the empty-list
            # rule of _parse_snapshot_entries); all-blank values are the
            # same shape in disguise.
            raise ValueError(
                f"snapshot replacement for {type_name} produced 0 usable "
                "values; refusing to wipe the type's vocabulary")
        type_spec["values"] = values
        info["types"][type_name] = len(values)
    if not info["types"]:
        info["note"] = ("no declared catalog-backed type was replaced (check the "
                        "snapshot's locale table and the model's declared types)")
    return model, info
