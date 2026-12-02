#!/usr/bin/env python3
"""
Servidor MCP (Model Context Protocol, JSON-RPC 2.0 sobre stdio) para controlar e testar
o plugin GB Render dentro de um Revit aberto com a ponte local ativada (GB_RENDER_MCP=1).

Zero dependencias externas: usa apenas a biblioteca padrao do Python 3.
"""

from __future__ import annotations

import json
import os
import sys
import urllib.error
import urllib.request
from pathlib import Path
from typing import Any

PROTOCOL_VERSION = "2024-11-05"
SERVER_INFO = {"name": "gbrender-mcp", "version": "1.0.0"}

TOOLS: list[dict[str, Any]] = [
    {
        "name": "gbrender_status",
        "description": "Mostra o projeto e vista 3D ativos no Revit, contas/chaves de IA configuradas e estado do cache do GB Render.",
        "inputSchema": {"type": "object", "properties": {}},
    },
    {
        "name": "gbrender_list_models",
        "description": "Lista os modelos de imagem disponiveis no Gateway local (OAuth), OpenAI API direta e Higgsfield.",
        "inputSchema": {"type": "object", "properties": {}},
    },
    {
        "name": "gbrender_extract",
        "description": "Extrai a vista 3D atual do Revit e gera as 4 camadas (clay, color-ID, depth, background) + manifesto BIM.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "quality": {"type": "string", "enum": ["1K", "2K", "4K"], "default": "2K"},
                "model": {"type": "string", "description": "Modelo alvo para alinhar a proporcao (ex.: gpt-image-2 ou gemini-2.5-flash-image)."},
                "prompt": {"type": "string"},
                "environment": {"type": "string"},
                "write_passes": {"type": "boolean", "default": True},
                "folder": {"type": "string"},
            },
        },
    },
    {
        "name": "gbrender_generate_render",
        "description": "Gera um render com IA da vista 3D atual escolhendo provedor (''=gateway, 'openai'=OpenAI API direta, 'higgsfield'=Higgsfield), modelo e qualidade.",
        "inputSchema": {
            "type": "object",
            "properties": {
                "provider": {"type": "string", "enum": ["", "openai", "higgsfield"]},
                "model": {"type": "string"},
                "quality": {"type": "string", "enum": ["1K", "2K", "4K"], "default": "2K"},
                "prompt": {"type": "string"},
                "environment": {"type": "string"},
                "folder": {"type": "string"},
                "reextract": {"type": "boolean", "default": False},
            },
        },
    },
    {
        "name": "gbrender_edit_object",
        "description": "Edita um objeto especifico do ultimo render usando mascara Color-ID e retorna as metricas de verificacao (changed_inside / changed_outside).",
        "inputSchema": {
            "type": "object",
            "required": ["instruction"],
            "properties": {
                "instruction": {"type": "string", "description": "O que mudar no objeto selecionado."},
                "object_index": {"type": "integer", "default": 0, "description": "Indice do objeto no manifesto ordenado por cobertura (0 = maior)."},
                "element_ids": {"type": "array", "items": {"type": "integer"}},
                "description": {"type": "string"},
                "provider": {"type": "string", "enum": ["", "openai", "higgsfield"]},
                "model": {"type": "string"},
                "folder": {"type": "string"},
            },
        },
    },
    {
        "name": "gbrender_select_in_3d",
        "description": "Seleciona e enquadra elementos pelos ElementIds na vista 3D do Revit.",
        "inputSchema": {
            "type": "object",
            "required": ["element_ids"],
            "properties": {
                "element_ids": {"type": "array", "items": {"type": "integer"}},
            },
        },
    },
    {
        "name": "gbrender_open_window",
        "description": "Abre a janela grafica do GB Render para a vista 3D ativa no Revit.",
        "inputSchema": {"type": "object", "properties": {}},
    },
]

TOOL_ROUTES: dict[str, tuple[str, str]] = {
    "gbrender_status": ("GET", "/status"),
    "gbrender_list_models": ("GET", "/models"),
    "gbrender_extract": ("POST", "/extract"),
    "gbrender_generate_render": ("POST", "/render"),
    "gbrender_edit_object": ("POST", "/edit"),
    "gbrender_select_in_3d": ("POST", "/select"),
    "gbrender_open_window": ("POST", "/open-window"),
}


def bridge_info() -> dict[str, Any]:
    local_app = os.environ.get("LOCALAPPDATA") or str(Path.home() / "AppData" / "Local")
    info_path = Path(local_app) / "GestaoBIM" / "gbai" / "run" / "gbrender-mcp.json"
    if not info_path.exists():
        raise RuntimeError(
            f"Ponte do GB Render nao encontrada ({info_path}). "
            "Abra o Revit com a variavel de ambiente GB_RENDER_MCP=1."
        )
    return json.loads(info_path.read_text(encoding="utf-8"))


def call_bridge(method: str, route: str, payload: dict[str, Any] | None = None) -> dict[str, Any]:
    info = bridge_info()
    url = info["url"].rstrip("/") + route
    data = json.dumps(payload or {}).encode("utf-8") if method == "POST" else None
    headers = {"Authorization": f"Bearer {info['token']}"}
    if data is not None:
        headers["Content-Type"] = "application/json"
    req = urllib.request.Request(url, data=data, headers=headers, method=method)
    try:
        with urllib.request.urlopen(req, timeout=360) as resp:
            return json.loads(resp.read().decode("utf-8"))
    except urllib.error.HTTPError as err:
        body = err.read().decode("utf-8", errors="replace")
        raise RuntimeError(f"HTTP {err.code}: {body}") from err


def send(msg: dict[str, Any]) -> None:
    sys.stdout.write(json.dumps(msg, ensure_ascii=False) + "\n")
    sys.stdout.flush()


def handle_message(msg: dict[str, Any]) -> None:
    msg_id = msg.get("id")
    method = msg.get("method", "")
    params = msg.get("params") or {}

    if method == "initialize":
        send({
            "jsonrpc": "2.0",
            "id": msg_id,
            "result": {
                "protocolVersion": PROTOCOL_VERSION,
                "capabilities": {"tools": {}},
                "serverInfo": SERVER_INFO,
            },
        })
        return

    if method == "notifications/initialized":
        return

    if method == "tools/list":
        send({"jsonrpc": "2.0", "id": msg_id, "result": {"tools": TOOLS}})
        return

    if method == "tools/call":
        name = params.get("name", "")
        args = params.get("arguments") or {}
        if name not in TOOL_ROUTES:
            send({
                "jsonrpc": "2.0",
                "id": msg_id,
                "result": {"isError": True, "content": [{"type": "text", "text": f"Tool desconhecida: {name}"}]},
            })
            return
        http_method, route = TOOL_ROUTES[name]
        try:
            result = call_bridge(http_method, route, args if http_method == "POST" else None)
            send({
                "jsonrpc": "2.0",
                "id": msg_id,
                "result": {"content": [{"type": "text", "text": json.dumps(result, ensure_ascii=False, indent=2)}]},
            })
        except Exception as exc:
            send({
                "jsonrpc": "2.0",
                "id": msg_id,
                "result": {"isError": True, "content": [{"type": "text", "text": str(exc)}]},
            })
        return

    if msg_id is not None:
        send({"jsonrpc": "2.0", "id": msg_id, "error": {"code": -32601, "message": f"Method not found: {method}"}})


def main() -> None:
    for line in sys.stdin:
        line = line.lstrip("\ufeff").strip()
        if not line:
            continue
        try:
            handle_message(json.loads(line))
        except Exception as exc:
            sys.stderr.write(f"gbrender-mcp error: {exc}\n")
            sys.stderr.flush()


if __name__ == "__main__":
    main()
