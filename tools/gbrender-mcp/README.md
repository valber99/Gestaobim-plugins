# GB Render MCP (`gbrender-mcp`)

Servidor MCP (Model Context Protocol, JSON-RPC 2.0 sobre `stdio`) para controlar e testar todas as funções do plugin **GB Render** dentro de uma sessão aberta do Revit.

## Como ativar

1. Defina a variável de ambiente `GB_RENDER_MCP=1` antes de abrir o Revit (ex.: no PowerShell: `$env:GB_RENDER_MCP="1"; & "C:\Program Files\Autodesk\Revit 2027\Revit.exe"`).
2. Ao iniciar, o plugin abre uma ponte HTTP **somente em `127.0.0.1`** com token Bearer aleatório por sessão salvo em `%LOCALAPPDATA%\GestaoBIM\gbai\run\gbrender-mcp.json`.
3. Registre o servidor MCP no seu cliente (Claude Desktop, Antigravity, Cursor etc.):

```json
{
  "mcpServers": {
    "gbrender": {
      "command": "python",
      "args": ["F:/Projetos/Gestaobim-plugins/tools/gbrender-mcp/server.py"]
    }
  }
}
```

## Ferramentas disponíveis

- `gbrender_status` — projeto/vista 3D ativos, contas/APIs configuradas e estado do cache.
- `gbrender_list_models` — lista modelos de imagem reais em Gateway local, OpenAI API direta e Higgsfield.
- `gbrender_extract` — extrai a vista 3D e gera `clay`, `color_id`, `depth`, `background` e `scene_manifest.json`.
- `gbrender_generate_render` — gera o render com qualquer provedor (`""`, `"openai"`, `"higgsfield"`), modelo e qualidade.
- `gbrender_edit_object` — edita um objeto por máscara Color-ID/RGBA e devolve `changed_inside`, `changed_outside` e `check_ok`.
- `gbrender_select_in_3d` — seleciona e enquadra elementos na vista 3D do Revit.
- `gbrender_open_window` — abre a interface do GB Render.
