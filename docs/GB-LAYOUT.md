# GB Layout (IA + ArchLang)

Plugin do ecossistema **Gestão BIM** para estudos rápidos de layout no Revit (**2025, 2026 e 2027**), integrado ao sistema de IA compartilhado (`Configurar IA` / `GBAi.Shared`) e ao compilador open-source **ArchLang** (`@chanmeng666/archlang`).

## Principais recursos

1. **4 estudos de layout em paralelo:** gera até 4 variações estratégicas (Conceito Aberto, Setorizado/Privativo, Circulação Otimizada e Flexível/Iluminado) e exibe em grade 2×2 com prévia vetorial instantânea, áreas e diagnósticos de validação.
2. **Refinamento por chat em 1 opção:** escolha apenas uma das opções geradas para ajustar livremente por chat, com histórico de revisões (voltar atrás), opção de **travar ambientes** que não devem mudar e aba com o código `.arch` editável.
3. **Móveis existentes convertidos em retângulos exatos:** ao capturar a planta ativa do Revit, todos os móveis (`Mobiliário`, `Gabinetes`, `Aparelhos Sanitários`, `Equipamento Especial`) são medidos em seu sistema local (`Width × Depth` reais) e mapeados com `id=rvt_<ElementId>`. Na execução aprovada, os móveis existentes são **movidos/rotacionados** no Revit e os móveis novos são criados como blocos retangulares 3D/2D (`DirectShape` em `OST_Furniture`) com as medidas exatas.
4. **Múltiplas entradas e referências:**
   - **Projeto existente no Revit:** captura paredes, portas, janelas, ambientes e móveis da planta ativa.
   - **Criar do zero (texto):** gera a partir do briefing.
   - **Imagem ou PDF (planta base e/ou referência de estilo):** rasteriza páginas de PDF automaticamente (via Windows PDF Runtime nativo ou `pdftoppm`) e envia ao modelo de IA multimodal.
   - **DWG / DXF:** extrai linhas e contornos de arquivos `.dxf` (leitor nativo; usa a unidade `$INSUNITS` do cabeçalho e, sem ela, adivinha mm/cm/m pelo tamanho) ou `.dwg` (importação temporária no Revit com `RollBack`, sem alterar o projeto).
5. **Execução segura no Revit:** aplica paredes, portas, janelas, ambientes e móveis em uma única `TransactionGroup` (**1 Ctrl+Z desfaz tudo**), permitindo escolher entre **aplicar direto na planta ativa** ou **criar na Opção de Projeto ativa (`Design Option`)**.
   - A API do Revit não muda a opção de um elemento depois de criado (`DESIGN_OPTION_ID` é somente leitura): o que é criado com uma opção ativa vai para ela. Por isso o modo "Opção de Projeto" exige uma opção **ativa** (senão avisa e não executa) e, nele, os móveis existentes ficam no lugar e o estudo ganha blocos novos.
   - Sobre um projeto capturado, paredes `w_rvt_*`, portas/janelas `op_rvt_*` e ambientes que já existem não são recriados; paredes novas desenhadas em cima de uma existente também são puladas. O relatório mostra quantos foram mantidos.
   - Paredes existentes que o estudo marca para demolir (`status demolish`) **não são apagadas**: recebem a fase de demolição da vista ativa (dá para desfazer nas propriedades da parede). Só acontece no modelo principal, sem Opção de Projeto ativa, e se a parede foi criada numa fase **anterior** à da vista; senão fica um aviso no relatório e nada muda.
   - Móveis são classificados pelo nome da família/tipo para o catálogo do ArchLang: mesa de cabeceira/criado-mudo → `nightstand`, mesa de centro → `coffee_table`, mesa lateral/de apoio → `side_table`, aparador → `sideboard`, cômoda → `dresser`, mesa de escritório → `workstation`, mesa de reunião → `meeting_table`; só "mesa de jantar" ou "mesa" sem qualificador viram `dining_table`.
   - O estudo é aplicado com a origem da **mesma** base usada na geração (Revit capturado, DXF/DWG ou nenhuma, para "do zero").
6. **Atualização fácil do ArchLang:** o pacote `@chanmeng666/archlang` fica isolado em `%APPDATA%\GestaoBIM\Layout\archlang` e pode ser instalado/atualizado com **1 clique** no botão **Instalar / Atualizar ArchLang** no cabeçalho da janela. O plugin lê `archlang spec` dinamicamente da versão instalada para manter os prompts da IA sempre sincronizados.

## Estrutura de código

- `src/GBAi.Shared` — estendido com `ChatMessage` e `ChatMessagesAsync` (chat multi-turno + visão multimodal).
- `src/GBLayout.Core` — `ArchLangRunner`, `ArchPlanParser`, `RevitToArchSerializer`, `LayoutStudyOrchestrator`, `DxfGeometryReader`, `PlanGeometry` (rotação, tamanho efetivo, ponto interno de ambiente, ids rastreáveis, parede sobreposta) e modelos puros.
- `src/GBLayout` — add-in WPF (`App.cs`, `ProjectExtractor.cs`, `PdfAndImageLoader.cs`, `LayoutExecutor.cs`, `PlanCanvasPreview.cs`, `LayoutWindow.cs`).
- `tests/GBLayout.Core.Tests` — testes unitários do parser (inclusive JSON fora do esperado), conversão de coordenadas, `PlanGeometry`, leitura dos diagnósticos/nota do ArchLang, serialização de móveis-retângulo, mapeamento de categorias/ambientes, leitor DXF (`$INSUNITS`) e extração de blocos `.arch`.
- `installer/GBLayout.addin`, `build/package-ia.ps1`, `build/package-gestaobim.ps1` — manifesto e empacotamento no instalador único.
