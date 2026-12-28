# Opus-MT (Xenova ONNX exports)

## Project specifics
- Xenova Opus-MT `vocab.json` ids are per pair and differ from SentencePiece ids; map by piece string, not by id.
- Merged decoder: step one runs with `use_cache_branch=false` and zero-length past tensors; later steps take only the `present.*.decoder.*` outputs and keep the `*.encoder.*` ones from step one; the start token `<pad>` is excluded from argmax; cache dims (heads, head size) come from `InferenceSession.InputMetadata` of `past_key_values.*`.
