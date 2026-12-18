#!/usr/bin/env python3
"""Check local Ollama connectivity and model availability for TerraBlind."""
import argparse, json, sys, urllib.request, urllib.error

def get_json(url):
    req=urllib.request.Request(url, headers={"Accept":"application/json"})
    with urllib.request.urlopen(req, timeout=5) as r:
        return json.loads(r.read().decode("utf-8"))

def main():
    ap=argparse.ArgumentParser(description="Check Ollama setup for TerraBlind")
    ap.add_argument("--host", default="http://127.0.0.1:11434")
    ap.add_argument("--model", default="qwen2.5:7b", help="Exact installed Ollama model tag")
    args=ap.parse_args(); host=args.host.rstrip("/")
    print("[1/3] Checking Ollama API...")
    try: tags=get_json(host+"/api/tags")
    except Exception as e:
        print("ERROR: Ollama is not reachable:",e); print("Start Ollama and retry."); return 2
    models=[m.get("name","") for m in tags.get("models",[])]
    print("OK: Ollama is running")
    print("[2/3] Checking requested model...")
    if args.model not in models:
        print("NOT FOUND:",args.model)
        print("Installed models:", ", ".join(models) if models else "(none)")
        print("Download it with: ollama pull "+args.model)
        return 3
    print("OK:",args.model)
    print("[3/3] Checking OpenAI-compatible endpoint...")
    try: data=get_json(host+"/v1/models")
    except Exception as e:
        print("ERROR: /v1/models unavailable:",e); return 4
    print("OK: OpenAI-compatible endpoint responds")
    print("\nTerraBlind configuration:")
    print("  Use Codex backend: OFF")
    print("  Agent API Key: (empty)")
    print("  Agent Base URL: "+host+"/v1")
    print("  Agent model: "+args.model)
    print("  Agent language: Русский / English / 中文")
    print("\nNote: this check does not prove tool calling works. The model must support tools/tool_calls.")
    return 0

if __name__=="__main__": sys.exit(main())
