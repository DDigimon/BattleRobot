#!/usr/bin/env python3
"""Run the parts-direct benchmark through a Chat Completions tool-calling model."""

import argparse
import hashlib
import json
import math
import os
from pathlib import Path
import sys
from urllib.error import HTTPError, URLError
from urllib.parse import urlsplit
from urllib.request import HTTPRedirectHandler, Request, build_opener

from design_tools import DesignTools, write_json


class AgentError(Exception):
    """An API or configuration error safe to show to the operator."""


class NoRedirect(HTTPRedirectHandler):
    """Keep the bearer token on the configured API endpoint."""

    def redirect_request(self, req, fp, code, msg, headers, newurl):
        return None


def completions_url(api_base):
    try:
        url = urlsplit(api_base)
        valid_address = url.hostname and (url.port is None or url.port > 0)
    except ValueError:
        raise AgentError("--api-base must be an HTTP or HTTPS URL.") from None
    if not valid_address or url.scheme not in ("http", "https"):
        raise AgentError("--api-base must be an HTTP or HTTPS URL.")
    if url.username is not None or url.password is not None or url.query or url.fragment:
        raise AgentError("Pass a plain API URL and keep credentials in the API key environment variable.")
    path = url.path.rstrip("/")
    if not path.endswith("/chat/completions"):
        path += "/chat/completions"
    return url._replace(path=path).geturl()


def ask_model(opener, url, model, token, timeout, messages, tools):
    payload = {"model": model, "messages": messages, "tools": tools}
    headers = {"Accept": "application/json", "Content-Type": "application/json"}
    if token:
        headers["Authorization"] = f"Bearer {token}"
    request = Request(url, data=json.dumps(payload).encode("utf-8"), headers=headers)
    try:
        with opener.open(request, timeout=timeout) as response:
            choice = json.load(response)["choices"][0]
            message = choice["message"]
    except HTTPError as exc:
        status = exc.code
        exc.close()
        hints = {
            400: "Check that this model supports Chat Completions function calling and that the request fits its context window.",
            401: "Check the API key environment variable.",
            403: "Check access to the model and API endpoint.",
            404: "Check the API base path and model ID.",
            429: "Check provider quota or rate limits.",
        }
        hint = hints.get(status, "Check the API endpoint and provider status.")
        raise AgentError(f"The model API returned HTTP {status}. {hint}") from None
    except (TimeoutError, OSError, URLError):
        raise AgentError("The connection to the model API failed or timed out.") from None
    except (ValueError, TypeError, KeyError, IndexError):
        raise AgentError("The provider did not return a Chat Completions response with a message.") from None
    if not isinstance(message, dict):
        raise AgentError("The provider returned an invalid assistant message.")
    return message, choice.get("finish_reason")


def run(args, token):
    endpoint = completions_url(args.api_base)
    output_dir = args.output_dir.resolve()
    if output_dir.exists() and (not output_dir.is_dir() or any(output_dir.iterdir())):
        raise AgentError("Choose an empty or new output directory for this run.")
    prompt = args.prompt.read_text(encoding="utf-8")
    design = DesignTools(args.sim_url, output_dir, args.runtime_dir.resolve())
    parsed_endpoint = urlsplit(endpoint)
    if token and parsed_endpoint.scheme != "https" and parsed_endpoint.hostname not in {"127.0.0.1", "localhost", "::1"}:
        raise AgentError("Use HTTPS when sending an API key to an endpoint outside this machine.")
    manifest = design.runtime / "SHA256SUMS"
    write_json(output_dir / "run.json", {
        "model": args.model,
        "prompt_sha256": hashlib.sha256(prompt.encode("utf-8")).hexdigest(),
        "runtime_manifest_sha256": hashlib.sha256(manifest.read_bytes()).hexdigest() if manifest.is_file() else None,
    })
    tools = design.tool_definitions
    allowed_names = {tool["function"]["name"] for tool in tools}
    messages = [{"role": "user", "content": prompt}]
    opener = build_opener(NoRedirect())
    print(f"Run output: {output_dir}", flush=True)
    turns = 0

    while args.max_model_turns is None or turns < args.max_model_turns:
        turns += 1
        message, finish_reason = ask_model(
            opener, endpoint, args.model, token, args.request_timeout, messages, tools
        )
        calls = message.get("tool_calls") or []
        if not calls:
            final_text = message.get("content") or message.get("refusal")
            if isinstance(final_text, str):
                print(final_text.replace(token, "[redacted]") if token else final_text)
            if finish_reason == "length":
                print("The model reached its output limit before recording a selection.", file=sys.stderr)
            else:
                print("The model stopped before recording a selection.", file=sys.stderr)
            return 2
        if not isinstance(calls, list):
            raise AgentError("The provider returned invalid tool_calls.")

        assistant = {"role": "assistant", "content": message.get("content"), "tool_calls": calls}
        # Some Chat Completions gateways require their reasoning or tool-call
        # signatures to be replayed. Keep them in the API conversation only.
        for field in ("reasoning_content", "extra_content"):
            if message.get(field) is not None:
                assistant[field] = message[field]
        messages.append(assistant)

        call_ids = set()
        for call in calls:
            if not isinstance(call, dict) or not isinstance(call.get("id"), str) or not call["id"]:
                raise AgentError("The provider returned a tool call without an ID.")
            if call["id"] in call_ids:
                raise AgentError("The provider returned duplicate tool call IDs.")
            call_ids.add(call["id"])

        for call in calls:
            result = execute_tool(design, allowed_names, call, token)
            if design.complete:
                result_path = output_dir / "result.json"
                report = json.loads(result_path.read_text(encoding="utf-8"))
                if isinstance(report, dict) and report.get("status") == "complete":
                    print(f"Design complete. Selection and evidence index: {result_path}")
                    return 0
                print(f"Selection recorded with incomplete trial evidence: {result_path}", file=sys.stderr)
                return 2
            messages.append({"role": "tool", "tool_call_id": call["id"], "content": result})

    print(f"Model turn limit reached. Partial results: {output_dir}", file=sys.stderr)
    return 2


def execute_tool(design, allowed_names, call, token):
    function = call.get("function")
    if call.get("type") != "function" or not isinstance(function, dict):
        return json.dumps({"error": "Only the supplied function tools are available."})
    name = function.get("name")
    if not isinstance(name, str) or name not in allowed_names:
        return json.dumps({"error": "Use one of the tool names in the supplied tool list."})

    try:
        raw_arguments = function.get("arguments", "{}")
        if token and isinstance(raw_arguments, str) and token in raw_arguments:
            return json.dumps({"error": "The arguments contained the model API credential."})
        args = json.loads(raw_arguments)
        if not isinstance(args, dict):
            raise ValueError("Function arguments must be a JSON object.")
        result = design.call(name, args)
        content = json.dumps(result, ensure_ascii=False, allow_nan=False)
    except (TypeError, ValueError, OSError, RuntimeError) as exc:
        content = json.dumps({"error": str(exc)}, ensure_ascii=False)

    return content


def positive_timeout(value):
    try:
        seconds = float(value)
    except ValueError:
        raise argparse.ArgumentTypeError("must be a positive number of seconds") from None
    if not math.isfinite(seconds) or seconds <= 0:
        raise argparse.ArgumentTypeError("must be a positive number of seconds")
    return seconds


def positive_turn_count(value):
    try:
        count = int(value)
    except ValueError:
        raise argparse.ArgumentTypeError("must be a positive integer") from None
    if count <= 0:
        raise argparse.ArgumentTypeError("must be a positive integer")
    return count


def main():
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument("--model", required=True, help="model ID used by the inference platform")
    parser.add_argument("--api-base", required=True, help="Chat Completions API base, including any version path")
    parser.add_argument("--api-key-env", default="BATTLE_ROBOT_API_KEY", help="name of the bearer-token environment variable")
    parser.add_argument("--sim-url", default="http://127.0.0.1:8766", help="URL of the running BattleRobot environment")
    parser.add_argument("--runtime-dir", type=Path, required=True, help="extracted BattleRobot runtime directory")
    parser.add_argument("--output-dir", type=Path, required=True, help="empty or new directory for the run")
    parser.add_argument("--prompt", type=Path, default=Path(__file__).with_name("DESIGN_PROMPT.md"), help="design task prompt")
    parser.add_argument("--request-timeout", type=positive_timeout, default=300, help="seconds per model request (default: 300)")
    parser.add_argument("--max-model-turns", type=positive_turn_count, help="optional cap on model requests")
    args = parser.parse_args()
    token = os.environ.get(args.api_key_env, "")
    if token and any(not 33 <= ord(char) <= 126 for char in token):
        parser.error("The API key must contain only visible ASCII characters.")
    try:
        return run(args, token)
    except KeyboardInterrupt:
        print("Run interrupted. Saved files remain in the output directory.", file=sys.stderr)
        return 130
    except (AgentError, OSError, ValueError, RuntimeError) as exc:
        error = str(exc).replace(token, "[redacted]") if token else str(exc)
        print(f"Error: {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    sys.exit(main())
