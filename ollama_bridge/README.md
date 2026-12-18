# TerraBlind Ollama helper

This helper checks that Ollama is running, the exact model tag is installed, and the OpenAI-compatible `/v1/models` endpoint responds. It is diagnostic only; TerraBlind talks directly to Ollama.

```powershell
python check_ollama.py --model qwen2.5:7b
```

If missing, install the model with `ollama pull qwen2.5:7b`. Use a model/version that supports tool calling. Then configure TerraBlind as described in `../Agent/README.md`.
