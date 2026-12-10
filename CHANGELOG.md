# Changelog

Desde a **0.4.0** os plugins saem num instalador único (cinco desde a 0.5.0), com uma versão só e a tag `v<versão>`.
Antes disso, cada um tinha a sua: **GB DWG Export** com tag `dwg-v<versão>` (prefixo "DWG" abaixo), **GB Famílias**
com `familias-v<versão>` (prefixo "Famílias") e GB Material Studio com `v<versão>`.


## 0.8.1 — Criar com IA: tudo paramétrico

### GB Famílias

#### Mudado
- **Revolução, tubo, transição e esfera acompanham os parâmetros.** Antes ficavam com a forma fixa mesmo no modo paramétrico. Agora cada ponto do croqui (perfil, caminho, centro, raio) fica preso ao plano de referência da sua medida, e o croqui inteiro nasce sobre um plano de referência quando a posição dele é uma conta.
- **Extrusões com lados inclinados** (trapézios, chanfros) também acompanham: os vértices ficam presos, não só as faces alinhadas aos eixos.
- **Famílias 2D com parâmetros**: item de detalhe e anotação aceitam medidas e tipos. Linhas, polilinhas, retângulos, regiões preenchidas, círculos e arcos ficam ligados aos parâmetros (no item de detalhe, por planos de referência; na anotação, que não aceita planos novos, por cotas rotuladas a partir da origem). O texto continua fixo.
- **Teste de flexão também no 2D**, traço por traço, com a mesma mensagem honesta no resultado.
- A prévia 2D acompanha os campos de medidas.

#### Corrigido
- Vaso sanitário, luminárias e outras peças torneadas fora do centro perdiam a ligação com os parâmetros de profundidade (o croqui ficava num plano fixo).
- **Anotação**: a nota de instrução do template da Autodesk ("Nota: Altere a categoria de família…") ficava dentro do símbolo criado e aparecia no projeto. O construtor agora a remove.
- O eixo de uma revolução podia ser arrastado por um plano vizinho ao mudar a largura ("o perfil não pode cruzar o eixo").

#### Limites conhecidos
- Tubo: o caminho precisa estar num plano de frente, de lado ou em planta; o tamanho da seção só acompanha quando o primeiro trecho segue um eixo.
- Em arcos 2D, os ângulos de início e fim são fixos; o texto não muda de lugar com os parâmetros.
- No modo "forma fiel" nada mudou: a geometria continua fixa.


## 0.8.0 — Criar famílias com IA

### GB Famílias

#### Novo
- **Criar com IA** (botão novo no painel Famílias): descreva a família e o plugin cria uma **família nativa do Revit (.rfa)**. A entrada pode ser um texto, uma foto ou croqui, uma ficha técnica em PDF ou os elementos selecionados no modelo.
- **Prévia antes de criar**: perspectiva, planta, frente e lateral desenhadas das mesmas peças que o Revit vai construir. Nada é criado antes de "Criar família".
- **Imagem ilustrativa opcional**: a IA desenha o objeto para conferir o estilo; pode servir de referência para a modelagem.
- **Dois modos**, à escolha em cada família:
  - *Paramétrica*: cada medida vira um plano de referência com cota rotulada, e as faces ficam travadas nos planos — os parâmetros movem a geometria, e os tipos saem com medidas diferentes.
  - *Forma fiel*: prioriza a aparência (revolução, tubo, transição), com a geometria fixa.
- **Categorias**: mobiliário, armários, modelo genérico, louças e metais, equipamento, luminária, **porta e janela** (hospedadas em parede, com o vão ligado a Largura e Altura), **item de detalhe** e **anotação** (2D).
- **Ajustes**: edite as medidas na janela (a prévia acompanha) ou peça a mudança por escrito ("acrescente uma prateleira") e a IA devolve a família ajustada.
- **Teste de flexão honesto**: depois de construir, o plugin muda as medidas dentro do Revit e confere peça por peça se a geometria foi junto. O resultado diz quantas acompanharam e quais ficaram fixas.
- **Destino**: salva o .rfa numa pasta à escolha e, se quiser, carrega no projeto aberto e já oferece posicionar.
- Materiais com cor, parâmetros de visibilidade (sim/não), fórmulas entre parâmetros e vazios (recortes).

#### Limites conhecidos
- No modo paramétrico, caixas, extrusões de lados retos e cilindros acompanham os parâmetros; revolução, tubo, transição e esfera ficam com a forma fixa (a API do Revit não cria cotas dentro do croqui). A janela avisa antes, e o teste de flexão confirma depois.
- Famílias 2D (detalhe e anotação) saem com o desenho fixo, sem parâmetros.
- Precisa dos templates de família (.rft) do conteúdo do Revit. Se não estiverem na pasta padrão, indique a pasta em "Pasta de templates…".


## 0.7.0 — GB Cotas revisado e ArchLang no instalador

### GB Cotas

#### Mudado
- **Escolha do modelo da IA** na janela do Cotar vista (antes usava sempre o modelo padrão; com a cota dele esgotada, caía nas regras sem dizer qual modelo acabou).
- **Relógio enquanto a IA planeja** e o tempo gasto no resultado.
- **A IA segue o perfil do escritório**: cotas completas só nos lados de "full_sides", e cada referência diz à IA em quais fachadas aparece.
- **Uma referência ruim não derruba a cadeia inteira**: sai só ela, e a janela lista o que saiu. Na cadeia das paredes fica uma face por parede (peça "espessura" para cotar as duas).

#### Corrigido
- **Muros e divisas do terreno entravam na caixa do prédio**: a cota total media o lote e a cadeia intermediária ia do muro até a casa. Agora só a edificação (as paredes ligadas entre si que delimitam ambientes) é cotada, e a janela avisa quantas paredes ficaram de fora.
- **Fachada em degrau**: vãos e paredes do trecho recuado ficavam fora das cadeias daquele lado.
- **Parede do pavimento de baixo vista na planta** gerava trechos de 15 cm nas cadeias; a face repetida sai.
- Aviso quando a vista já tem cotas (as novas desviam delas e ficam mais afastadas).

### GB Layout

#### Mudado
- **ArchLang incluído no instalador**: o compilador de plantas (ArchLang 1.72.1) vem com o Gestão BIM, junto com um Node.js portátil, em `%APPDATA%\GestaoBIM\Tools\archlang`. O usuário não instala Node nem clica em "Atualizar ArchLang" — o botão saiu; a versão sobe com o plugin.
- **Estudos mais limpos**: o plugin agora cobra da IA *todos* os avisos do `archlang validate --strict` (antes cobrava uma lista de códigos que o ArchLang não tem, e "passagem estreita" ou "porta bloqueada" passavam). O ArchLang roda `fix` e `repair` sozinho antes de conferir.
- **Mais rápido**: as conferências do ArchLang rodam em paralelo, e a correção pela IA tem no máximo 2 voltas (antes 3), com a melhor versão guardada entre elas.
- **Prévia só da planta**: sem carimbo e tabela de ambientes, a planta ocupa a imagem toda. O exemplo que a IA recebe passou a ser uma planta que não tem nenhum aviso.
- **Cada opção aparece quando fica pronta**, sem esperar as outras; cancelar mantém as que já saíram.

#### Corrigido
- Uma "correção" da IA que apagava ambientes ou móveis para sumir com os avisos podia ganhar da planta completa; agora conta como piora.
- Se a primeira resposta da IA vier vazia, o estudo tenta de novo uma vez em vez de sair com erro. Cota esgotada (429) mostra qual modelo acabou e pede para escolher outro.
- O tempo de espera pela IA subiu de 5 para 10 minutos (vale para todos os plugins): uma planta completa num modelo "high" passava do limite.

## 0.6.1 — ferramentas do Nano Banana 3 no GB Render

### Adicionado
- **Fundo transparente (PNG)**: render só da edificação, sem céu nem entorno, pelo `imageConfig.background = TRANSPARENT` do Nano Banana 3. O relatório diz se a imagem veio mesmo com canal alfa.
- **Ampliar 4K / 8K**: amplia o render atual sem redesenhar a cena (tarefa `UPSCALE`). 8K exige uma imagem 2K ou maior.
- **Edição com máscara nativa**: com o Nano Banana 3, o render anterior vai marcado como imagem base e a área do objeto como máscara (`BASE_IMAGE` + `MASK`). A composição local continua garantindo que nada fora do objeto mude; gateways que recusam os campos novos recebem o pedido de antes.
- **Cor exata (hex)** na edição de objeto, ex.: `#C8A27A`.

### Alterado
- Gateway CLIProxyAPI atualizado para 8.1.19, com espera pelo registro dos modelos das contas e nova tentativa na outra conta quando o Google pede verificação ("Verify your account").

## 0.6.0 — GB Layout, Nano Banana 3 e revisão de todos os plugins

### Adicionado
- **GB Layout (Estudo de Layout)**: novo plugin no instalador, com estudos rápidos de layout por IA (ArchLang) a partir da planta ativa do Revit ou de imagens/PDFs de referência.
- **Nano Banana 3 no GB Render**: o modelo `gemini-nano-banana-3` passa a ser o padrão recomendado para contas Antigravity. O gateway local recebe um catálogo de modelos próprio (snapshot do CLIProxyAPI 8.1.1 + modelos extras) para liberar ids que a conta já aceita.
- **Aviso de nova versão leva ao site**: o botão de baixar do aviso e do "Sobre" abre https://gestaobim.com/plugins (antes abria a página de releases do GitHub).
- **Edição de objeto com guia de geometria**: a edição localizada do GB Render envia também o passe de geometria, para a IA mudar só a superfície e não a forma do objeto.

### Corrigido
- **GB Material Studio (Organizar materiais)**: o Revit 2025 fechava sozinho em projetos grandes ao ler os parâmetros dos recursos físicos/térmicos dos materiais (AccessViolation). A varredura agora pula esses elementos internos.
- **GB Render**: vistas 3D sem recorte e fora da tela não geram mais erro — o render enquadra o modelo inteiro e avisa como recortar.
- **GB Famílias**: famílias baixadas não aparecem mais como "não baixadas" depois de trocar a pasta da biblioteca.
- Revisão geral de GB Cotas, GB DWG Export, GB Famílias e GB Material Studio (robustez, mensagens e interface), com novos testes.

## 0.5.9 — GB Render (OpenAI direta, fidelidade de render/edição, nova UI e ponte MCP)

### Adicionado
- **Seletor explícito de provedor e modelo no GB Render**: escolha direta na janela do render entre *Gateway local (Contas OAuth)*, *OpenAI API direta (Chave API)* e *Higgsfield (MCP)*, com consulta ao vivo dos modelos disponíveis na conta OpenAI (`GET /v1/models`), botão de atualizar e avisos claros para modelos texto→imagem.
- **Nova janela *Configurar IA* em abas**: separação em *Contas e APIs* e *Modelos e Privacidade*, com resumo de conexões ativas no topo e aviso contextual quando há tanto conta ChatGPT Codex (OAuth) quanto chave OpenAI API configuradas.
- **Pré-visualização por camadas no GB Render**: alternância entre *Render final*, *Clay*, *Color-ID*, *Profundidade* e *Fundo*, com opção de destacar o objeto selecionado.
- **Ponte MCP opcional para o GB Render** (`tools/gbrender-mcp/`): servidor stdio (Python, sem dependências) + ponte HTTP local opt-in (`GB_RENDER_MCP=1`) com token aleatório para automatizar extração, render, edição localizada e seleção no 3D.

### Corrigido
- **OpenAI API direta (`/v1/images/edits`)**: eliminou o erro `503 auth_not_found` do gateway local ao rotear a chave OpenAI diretamente para `api.openai.com` quando selecionado; removeu o cabeçalho `x-goog-api-key` indevido e passou a identificar a OpenAI nas mensagens de erro.
- **Fidelidade geométrica e edição localizada no OpenAI**: parou de enviar `color_id`/`depth`/`background` em `image[]` (que causava paredes coloridas), ajustou as proporções dos passes para `3:2`, `2:3` e `1:1` nos modelos `gpt-image-*`, passou a converter a máscara binária em PNG RGBA oficial no campo `mask` e compacta automaticamente prompts acima do limite de 32.000 caracteres.
- **Compatibilidade com novos modelos OpenAI (`gpt-image-2.6-flare` / `sunburst`)**: retry automático sem parâmetros não suportados (`input_fidelity`/`quality`) quando a API retorna HTTP 400.
- **Catálogo de modelos Higgsfield (MCP)**: parou de listar parâmetros de schema (`output_format`, `medias`, `style_id`, `enable_image_search`) como se fossem modelos no seletor.
- **Janela do GB Render**: corrigiu corte horizontal de controles, restauração do placeholder ao sair do campo, limpeza do status "gerando…" em caso de erro/cancelamento e sincronização das configurações ao fechar *Configurar IA*.


## 0.5.8 — Conta Higgsfield (MCP)

### Adicionado
- **Conta Higgsfield no GB Render**: em *Configurar IA* há uma seção **Conta Higgsfield (MCP)** para conectar a sua
  conta em higgsfield.ai pelo login do site (OAuth com PKCE; nada de chave de API). O render escolhe entre o gateway
  e a conta Higgsfield, e o modelo de imagem vem do catálogo da conta (`nano_banana_pro` como padrão).
- **Aviso de créditos**: cada imagem gerada pela conta desconta créditos — o MCP não tem os modelos de plano
  ilimitado do site. O saldo pode ser consultado pelo botão *Atualizar saldo*.
- **Imagens de referência**: o conector envia as referências do render pelo próprio MCP (`media_upload` →
  `media_confirm`) e usa o id delas na geração.

### Corrigido
- **GB DWG Export não apaga mais o desenho anterior quando a exportação falha**: o arquivo que já estava na pasta é
  guardado como `.gb-bak` até o Revit terminar e volta ao lugar se a exportação for recusada (antes ele era apagado
  antes de exportar e uma recusa deixava a pasta sem o desenho antigo e sem o novo).
- **GB Material Studio (excluir não usados)**: quando o Revit não consegue reconferir o que ficou sem uso, a exclusão
  não acontece — antes a lista da varredura era apagada mesmo assim, podendo levar um material que voltou a ser usado.
  A contagem de referências trocadas em tipos compostos também só conta a camada depois que o tipo aceita a mudança.
- **Aviso de nova versão (todos)**: a versão mais nova é comparada como número (0.5.10 vem depois de 0.5.9); antes a
  ordem era de texto e o quadro podia anunciar a versão errada.
- **Conta Higgsfield**: só uma recusa definitiva do servidor (token vencido ou revogado) desfaz a conexão; servidor fora
  do ar, limite de pedidos ou resposta estranha na renovação agora pedem para tentar de novo em vez de desconectar.
- **GB Render**: o rótulo *Trocar o céu e o entorno* quebra em duas linhas em vez de ser cortado, e a pasta de saída
  não leva mais as chaves do nome da vista (`{3D}` vira `3D`).
- **GB Famílias (login)**: quando a porta de retorno do navegador está ocupada, o soquete é fechado antes de tentar a
  próxima porta.
- **GB Render com a conta Higgsfield salvava o clay no lugar do render**: o MCP devolve, junto do trabalho, o
  endereço das imagens de referência que enviamos — e esse era o endereço baixado. Agora o render espera o
  trabalho (`job_display`/`show_generations`) e só aceita a imagem cujo nome carrega o id do trabalho; se o que
  voltar for uma referência, o plugin avisa em vez de salvar uma imagem errada.
- **GB Render com o gateway fora do ar**: quando o provedor de imagens é a conta Higgsfield, o render continua
  funcionando mesmo sem o gateway local; só o planejamento por texto avisa o que falta configurar.

## 0.5.7 — GB Cotas, GB Material Studio e o aviso de versão nova

### Melhorado
- **Aviso de versão nova (todos os plugins)**: o botão da faixa agora se chama **Nova versão** e, na primeira vez que um plugin vê uma versão mais nova, o Revit abre um quadro com o botão *Baixar o instalador agora* — uma vez por sessão do Revit, sem repetir. Antes o único sinal era a bolinha vermelha no ícone do botão "Sobre", fácil de não ver.
- **GB Cotas (ambientes)**: o plugin passou a ler os ambientes da vista pelo próprio Revit (`SpatialElement.GetBoundarySegments`), com as paredes e as aberturas que delimitam cada um. Cadeia de ambiente é ancorada no retângulo do ambiente e desenhada **dentro** dele, uma em cada direção — é o "cotar os banheiros por dentro" que a documentação prometia e não existia. Os ambientes são escolhidos pela seleção no Revit, pelo nome citado no pedido ("cote os banheiros por dentro") ou pela IA.
- **GB Cotas (IA não substitui mais as regras)**: as cadeias válidas da IA entram no plano e as regras do escritório completam os lados e níveis que ela deixou vazios. Ligar a IA deixou de poder entregar menos cadeias do que as regras sozinhas; a origem do plano (`Ai`, `AiWithRules`, `AiThenRules`, `Rules`) vai para o relatório.
- **GB Cotas (pilares)**: as faces dos pilares entram como referência em planta estrutural (e arquitetônica com pilares), a partir da geometria do pilar — dá para cotar pilar a pilar.
- **GB Cotas (janela)**: dois botões no lugar do antigo *Planejar cotas* + caixa "Usar IA" — **Cotar com regras** (offline e determinístico) e **Planejar com IA** — e uma **prévia desenhada** da planta com as cadeias planejadas, que mostra só as cadeias marcadas.
- **GB Cotas (perfil)**: `DimensionTypeName` escolhe o tipo de cota pelo nome (vazio = tipo padrão da vista) e `RoomOffsetPaperMm` controla o afastamento da linha dentro do ambiente.
- **GB Cotas (prompt da IA)**: o prompt passou a levar só as referências que encostam em alguma fachada, as dos ambientes e as duas pontas de cada direção (teto de 700), em vez da vista inteira — menos contexto, menos custo e melhor escolha.
- **GB Material Studio (janela)**: o organizador virou modeless e a varredura roda em segundo plano, em passos
  curtos, com barra de progresso e **Cancelar** — o Revit continua respondendo e o resultado fica na tela até
  **Atualizar**.
- **GB Material Studio (duplicados)**: dois critérios — *só aparência* (cor, padrões, transparência e o conteúdo
  completo do material de render, com o caminho das texturas normalizado) e *aparência + classe* — e a escolha do
  principal pelo usuário (**Tornar principal**), com o mais usado como padrão.
- **GB Material Studio (consolidar)**: **Consolidar duplicados** troca as referências dos duplicados pelo
  principal — camadas dos tipos compostos, parâmetros de material, material de categoria e faces pintadas (com a
  contagem do que será repintado antes de confirmar) — e exclui só o que o Revit confirma sem uso. Um passo de
  desfazer.
- **GB Material Studio (onde é usado)**: o painel **Onde é usado** lista tipo, instância, categoria e pintura de
  cada material, com a contagem de faces pintadas.
- **GB Material Studio (aparências órfãs)**: a exclusão dos não usados leva junto os materiais de aparência que
  nenhum material usa.
- **GB Material Studio (miniatura)**: a lista mostra a textura do material quando existe (senão a cor).
- **GB Material Studio (famílias)**: **Analisar famílias** abre cada `.rfa` carregado, sem salvar, e conta o
  material sem uso dentro dele.
- **GB Material Studio (relatório)**: **Exportar CSV** grava nome, classe, usos, situação, duplicado de e onde é
  usado (separador `;`), mais o resumo das famílias.

### Corrigido
- **GB Cotas (cotas de 15 cm)**: as duas faces da mesma parede não viram mais duas referências na cadeia intermediária; fica a face de fora do prédio.
- **GB Cotas (documentação)**: o exemplo "cotar os banheiros por dentro" agora é possível; a limitação de núcleo de parede ficou explícita.
- **GB Material Studio (assinatura)**: dois materiais de bibliotecas diferentes com a mesma aparência não são mais
  dados como diferentes por causa de propriedades internas do asset (versão, GUID, nome local) e do caminho da
  textura.

### Conhecido
- **GB Material Studio (limpar família)**: o organizador só analisa o `.rfa`; limpar dentro da família exige salvar
  cada arquivo, e o Revit não desfaz alteração feita em outro documento.

## 0.5.6 — GB Render no dia a dia: janela própria, enquadramento da vista e edição de um objeto

### Melhorado
- **GB Render (janela)**: a janela agora é modeless e aparece na barra de tarefas, então **minimizá-la minimiza só ela** — antes ela era modal e filha do Revit, e minimizar a janela levava o Revit inteiro junto. O mesmo tratamento foi dado às janelas do **GB Cotas** e do **GB Famílias**; as janelas que dependem do fluxo modal do Revit continuam presas a ele, de propósito.
- **GB Render (enquadramento)**: o render passou a usar **o que está na tela**. Com *Recortar vista* ligado vale o contorno do recorte; com o recorte desligado o plugin lê o retângulo de zoom da janela aberta em vez de recusar a vista com um aviso. Se a vista estiver afastada a ponto de mostrar o modelo inteiro, aparece um aviso na janela em vez de entregar a imagem sem dizer nada.
- **GB Render (editar um objeto)**: escolher um elemento na lista destaca ele na imagem de prévia (máscara por elemento sobre o render) e o novo **Mostrar no 3D** seleciona e enquadra o elemento no Revit. O **Editar** manda para a IA a máscara só daquele objeto.
- **GB Render (materiais)**: até 3 miniaturas de textura dos materiais do projeto entram no pedido, tiradas do asset de aparência (PNG de até 300 KB; material de cor sólida não gera miniatura) e descritas no prompt com os dados do grupo certo.
- **GBAi (modelo de imagem)**: a lista de modelos mostra só os que geram imagem, com `(automático — o plugin escolhe)` no topo e a contagem no tooltip; adicionalmente a verificação de nome de modelo foi ampliada (imagen, dall-e, banana, flux, sdxl, ideogram, recraft, midjourney, firefly, kolors, seedream, hidream).
- **Erros de uso da IA**: limite de uso do provedor (HTTP 429) passou a virar uma mensagem clara na janela, não uma exceção crua.

### Corrigido
- **GB Render (prompt)**: o texto do usuário deixou de ir duplicado no prompt e a chave da miniatura de material passou a ser o material do elemento (antes recebia o nome da família).
- **GB Render (manifesto e proporção)**: cada grupo leva o elemento dominante com categoria, tipo, material, fabricante e modelo; a janela da câmera é expandida — nunca cortada — até a proporção escolhida, então a imagem não sai achatada.
## 0.5.5 — Revisão geral de estabilidade, UX de cadastro, múltiplos Revits e desinstalador no `.exe`

### Melhorado
- **GB Famílias (cadastro e conta na interface)**: botão **Entrar / Sair** agora visível na barra de status da biblioteca, acompanhado do botão **Criar conta** (também presente em **Configurações** e na janela de login) abrindo diretamente **[https://cadastro.gestaobim.com](https://cadastro.gestaobim.com)**; mensagem de conta pendente de aprovação atualizada com o endereço de cadastro.
- **Instalador e desinstalador**: `Install.ps1` agora copia `Desinstalar.bat` e `Uninstall.ps1` para `%APPDATA%\GestaoBIM\` (permitindo desinstalar mesmo quando instalado pelo `.exe`), aplica `Unblock-File` também nos arquivos `.addin` e remove resíduos `pending/` e `-wal`/`-shm` na desinstalação; empacotamento `.zip` migrado para `System.IO.Compression.ZipFile` (sem limite de 2 GB do PowerShell 5.1) e saída UTF-8 corrigida no instalador gráfico (`SetupStub.cs`).
- **Atualizações (`AboutHub` e `UpdateNotifier`)**: suporte à variável compartilhada `GB_NO_UPDATE_CHECK=1` para desligar a verificação nos cinco plugins, aviso correto na janela **Sobre** quando não há conexão com a internet (em vez de informar versão mais recente) e escrita atômica de `update-check.json`.
- **GB Cotas**: perfil de regras (`perfil-regras.json`) recarregado automaticamente ao clicar em **Planejar cotas** após editar via **Abrir regras…**.
- **GB Material Studio**: rotação automática de backups `.bak.*` do banco de favoritos mantendo os 5 mais recentes.
- **Documentação**: revisão completa de `README.md`, `CONTRIBUTING.md`, `docs/*` e `tools/gbfam/README.md` refletindo os 5 plugins, os painéis atuais e o fluxo de cadastro.

### Corrigido
- **GB Famílias (downloads e catálogo)**: recuperação automática de erro HTTP `416` em arquivos `.part` inválidos ou já completos, reaproveitamento de `.part` íntegro antes de baixar novamente, streaming em disco no download de snapshot do catálogo, gravação atômica de deltas e atualização de `catalog.version` no commit.
- **GB Famílias (interface e sessão)**: remoção de leitura síncrona do SQLite na UI a cada atualização da conta, retry real de sincronização do catálogo após login, abertura da pasta real para famílias reconhecidas em subpastas, atualização imediata da lista ao remover item da coleção atual, checagem estruturada `FamilyCompat.CanOpen`, proteção contra race/desconexão vazia no `LoopbackListener` e fila segura no `RevitDispatcher` quando o Revit recusa o `ExternalEvent`.
- **GBAi (`GatewayHost` e `AiClient`)**: corrigido `DeleteStaleConfigs()` que apagava o `config.yaml` de uma instância viva do Revit ao abrir uma segunda instância; payload JSON para `/v1/images/generations` sem imagens de entrada, tratamento seguro de base64 inválido/timeout e alinhamento de modelos `dall-e` e `imagen`.
- **GB Render**: corrigida pilha de elementos aninhados e colisão de chaves entre múltiplas instâncias do mesmo vínculo RVT no `SceneExtractor`, envio do MIME real em edições sucessivas, redação do token de sessão nos relatórios e decodificação WPF na thread de interface.
- **GB DWG Export**: tratamento de erro de disco/permissão ao exportar configurações (`.zip`).
- **Atualização em segundo plano**: corrigido vazamento de inscrição no evento `Idling` do Revit nos `UpdateNotifier` de Material Studio, DWG Export e Famílias quando não há versão nova.
- **Motor `gbfam` (Rust)**: corrigida detecção de marcador `FF D9` em previews JPEG, proteção contra pânico de slice em `parse_json_object` e Unicode em `sanitize`, checagem de status HTTP antes do parse JSON no `enrich` e `VACUUM INTO ?1` parametrizado.

## 0.5.4 — Novo endereço de login/cadastro (`gestaobim.com`) e melhorias de portabilidade

### Melhorado
- **GB Famílias (login e cadastro)**: autenticação atualizada para `https://auth.gestaobim.com` e cadastro de acesso à biblioteca disponível em **`https://cadastro.gestaobim.com`** (com link em destaque no início do `README.md` e em `docs/GB-FAMILIAS.md`).
- **Portabilidade e CI**: corrigido tratamento de separadores de caminho no `GBFamilias.Core` (testes 100% verdes em Windows e Linux) e generalizados caminhos padrão nos scripts de desenvolvimento e no motor `gbfam`.
- **Comunidade open-source**: adicionados `CONTRIBUTING.md`, modelos de Issues/PR e GitHub Discussions habilitado.

## 0.5.3 — Botão único do GB DWG Export e novos ícones modernos HiDPI

### Melhorado
- **GB DWG Export**: todos os comandos da faixa de opções (Exportar folhas, Model space, Layout único, Exportar vistas
  e Configurações) foram unificados em **um único botão clicável (`Exportar DWG`)** que abre diretamente a interface
  modernizada de exportação (com seleção de Folhas/Vistas, todos os modos de saída e botões *Exportar config.* /
  *Importar config.* no cabeçalho).
- **Novos ícones em todos os 5 plugins**: toda a identidade visual dos botões do Revit foi redesenhada em estilo
  moderno, consistente e representativo (`64×64` a `192 DPI`, nítido em monitores HiDPI sem cortes no Ribbon) para
  **GB Material Studio**, **GB DWG Export**, **GB Famílias**, **GB Cotas**, **GB Render** e **Sobre**.

## 0.5.2 — Nova interface, barra organizada, logo GBiM e correções no GB Render

### Melhorado
- **Barra de plugins (Ribbon)**: `Configurar IA`, `Cotar vista` e `Render com IA` agrupados no painel único **IA**;
  no **Exportar DWG**, *Exportar* e *Importar configurações* unificados no botão dropdown **Configurações**.
- **GB Famílias**: nova interface moderna com cabeçalho escuro, cards arredondados, grade responsiva (ajusta
  automaticamente o número de colunas à largura da janela), ações fixas no rodapé do painel de detalhes, filtro
  **Somente baixadas** visível e remoção do filtro redundante *Pasta de origem*.
- **GB Render, GB Cotas e Configurar IA**: interface unificada em cards com barra de progresso, pré-visualização da
  imagem renderizada/clay direto na janela do **GB Render**, carregamento automático de modelos ao abrir **Configurar
  IA** com aviso se um modelo de texto for selecionado para render, botões *Marcar/Desmarcar todas* no **GB Cotas** e
  cancelamento seguro ao fechar qualquer janela.
- **Janela Sobre (`AboutHub`)**: aviso de atualização e botão **Baixar Gestão BIM** exibidos uma única vez para o
  instalador único.
- **Instalador (`GestaoBIM-Setup-0.5.2.exe`)**: novo ícone multi-resolução e logo **GBiM** no cabeçalho da janela.

### Corrigido
- **GB Render**: corrigido erro `400` de `aspect_ratio` mapeando a proporção da vista 3D para o valor suportado mais
  próximo na API Gemini, com fallback automático sem `imageConfig` para modelos que não habilitam `aspect_ratio`, e
  seleção automática de modelo de imagem caso um modelo de texto esteja salvo.

## 0.5.1 — Instalador gráfico, busca IA em RAM e correções de estabilidade

### Novo
- **Instalador gráfico (`GestaoBIM-Setup-0.5.1.exe`)**: interface nativa do Windows (sem abrir janela preta de CMD),
  com seleção das versões do Revit (2025, 2026 e 2027), barra de progresso real, painel de detalhes expansível e
  suporte completo a `/quiet`.

### Melhorado
- **GB Famílias (`gbfam.exe`)**: os vetores das 41.762 famílias agora são carregados uma única vez em memória RAM
  (`VectorIndex` contíguo), eliminando leituras repetidas do SQLite e tornando a busca semântica quase instantânea;
  banco aberto em modo somente leitura (`READ_ONLY`) e ordenação segura com `total_cmp`.
- **GB Famílias**: buscas sem filtros laterais não serializam mais os 41.762 IDs em JSON; abertura da biblioteca não
  trava mais a UI com varredura síncrona de pasta de downloads.

### Corrigido
- **GB Famílias**: corrigido erro *"The command to place an instance of this family is disabled"* e o travamento do
  Revit ao inserir famílias MEP/perfis/anotações (captura de `Autodesk.Revit.Exceptions.InvalidOperationException` e
  aviso WPF vinculado à janela do plugin).
- **GB Famílias**: corrigido lock em `LibraryDb.Dispose()`, crash ao fechar a janela durante download/inserção,
  botão "Aplicar agora" de atualização de catálogo e streaming atômico em disco no `CatalogSync`.
- **GB IA / Cotas / Render**: escape de `\r`/`\n` no `config.yaml`, proteção contra perda de `keys.dat` em
  `IOException` transitório, timeout de 2 s no `Mutex` ao fechar o Revit, validação de `ProcessName` em `KillPid`,
  tratamento de `NewDimension` nulo e eixos invertidos no `GB Cotas`, e `OnLinkBegin` seguro no `GB Render`.
- **Instalador (`Install.ps1` / `SetupStub.cs`)**: suporte a múltiplas versões do Revit selecionadas, cópia atômica
  do catálogo, caminhos absolutos do Windows e limpeza garantida de arquivos temporários em `finally`.

## 0.5.0 — GB Cotas e GB Render (IA) no instalador único

### Novo
- **GB Cotas** (painel Cotas): cota a planta aberta com **cotas nativas do Revit**. Pega faces
  de paredes, aberturas e eixos e monta as cadeias interna, intermediária e externa de cada lado. Afasta as linhas
  para que não se sobreponham entre si, às paredes, tags e cotas existentes. Funciona **só por regras, sem IA**. Com IA,
  o modelo sugere quais cadeias criar a partir do pedido ("cote as fachadas e os banheiros por dentro") e o plugin
  confere cada referência antes de cotar. O que não passa é recusado com o motivo.
  - Antes de gravar, mostra a lista de cadeias para marcar e desmarcar. Grava numa transação só (um Ctrl+Z desfaz
    tudo), relê cada cota e desfaz a cadeia se o Revit medir algo diferente do plano. Salva um `autodim_audit.json`.
  - Perfil de regras editável (afastamentos em mm de papel, lados, faixa da fachada) em `%APPDATA%\GestaoBIM\Cotas`.
  - Plantas giradas: as cotas seguem a direção dominante das paredes.
  - Cortes e elevações ainda não são cotados: a vista é recusada com o motivo.
- **GB Render** (painel Render): render da vista 3D aberta com um modelo de imagem. O plugin rasteriza a geometria e
  gera quatro camadas alinhadas pixel a pixel: clay, cores por elemento, profundidade e fundo. Junta a elas um
  manifesto com a categoria, a família, o material e a caixa na tela de cada objeto. **Edição pontual**: marque objetos
  e peça a troca só deles. O plugin confere se a imagem mudou fora da máscara.
  Perspectivas precisam estar com **Recortar vista** ligado (sem recorte, o Revit usa um enquadramento que a API não
  informa).
- **Configurar IA** (painel IA): conecta uma **chave de API** (Gemini, Claude ou OpenAI, guardada com DPAPI) ou uma
  **assinatura** (Claude Code, ChatGPT Codex, Antigravity), escolhe o modelo de cada tarefa e testa a conexão. Entrar
  com assinatura mostra antes o aviso sobre os termos de uso do provedor.
- Gateway local: o **CLIProxyAPI 8.1.1** original (MIT), conferido por SHA-256. Escuta só em `127.0.0.1`, usa uma senha
  nova por sessão e um limite de 64 MB por pedido. O painel de gerenciamento fica desligado e a pasta de contas só pode
  ser lida pelo usuário. Ele fecha junto com o Revit.

### Alterado
- **GB Famílias**: catálogo atualizado para a versão **4** com **41.762 famílias únicas** (40.328 com preview embutido),
  100% enriquecidas com descrição, categoria e tags por IA e indexadas para busca semântica por texto e imagem.
- O instalador único leva os **cinco** plugins, com uma versão só (0.5.0), e um `THIRD-PARTY.txt` com as licenças de
  terceiros.
- O desinstalador remove também o gateway de IA. As contas conectadas ficam.

## 0.4.1 — GB DWG Export: folhas completas no DWG mesclado

### Corrigido
- GB DWG Export: a folha mesclada saía **sem carimbo, tabelas, textos e legendas**. O layout só enquadrava o model
  space, e tudo o que o Revit põe no espaço de papel se perdia. Agora cada layout é **o espaço de papel da folha**,
  copiado do DWG que o Revit exporta, com as viewports apontando para as vistas no model space.
- GB DWG Export: com uma configuração de exportação do projeto que grava as vistas como xref (`MergedViews` desligado),
  as vistas sumiam do desenho mesclado. Ao juntar, as vistas agora são sempre mescladas na folha.
- GB DWG Export: o papel do layout vem do **carimbo** da folha. O contorno da folha, usado antes, inclui as vistas
  deixadas fora do carimbo e dava um papel enorme (2824 x 1544 mm numa folha A2).
- GB DWG Export: as imagens que o Revit grava ao lado do DWG (logos, renders) são copiadas para a pasta do desenho
  mesclado.
- GB DWG Export: uma mesclagem com muitas folhas é dividida em várias execuções do motor, para não passar do limite
  da linha de comando do Windows.

### Alterado
- GB DWG Export: o **model space** junta todas as vistas, de todas as folhas, lado a lado (plantas, cortes, fachadas).
- GB DWG Export: o **layout único** põe as folhas inteiras lado a lado numa só página.
- GB DWG Export: **Exportar vistas** junta as vistas marcadas num só DWG, lado a lado no model space (o padrão), ou
  grava um arquivo por vista.
- GB DWG Export: os layouts Layout1 e Layout2 vazios não aparecem mais no desenho mesclado.

## 0.4.0 — instalador único Gestão BIM

A partir desta versão os três plugins saem juntos, com **uma versão só** e a tag `v<versão>`.

### Alterado
- **Instalador único** `GestaoBIM-Setup-0.4.0.exe`: os três plugins, o catálogo de famílias (banco com previews e
  dados de busca) e a busca por IA (`gbfam.exe` e modelos). Só os `.rfa` das famílias ficam de fora (vêm do servidor).
  Não há mais instaladores separados por plugin.
- GB Famílias, **Configurações** com só três coisas: a **pasta das famílias**, o **espaço usado** (**Sem limite**, o
  novo padrão, ou **Limitar a N GB**) e a **conta**. Saíram da tela o modo "Pasta local (avançado)", o caminho do
  `gbfam.exe` e a chave da busca por IA (a busca por IA está sempre disponível; a janela da biblioteca tem a chave dela).
- GB Famílias, **pasta onde você já tem famílias**: o plugin reconhece as que já estão lá (pelo caminho da biblioteca
  ou, se estiverem organizadas do seu jeito, pelo nome do arquivo e o tamanho), confere o SHA-256 ao inserir e não
  baixa de novo.
- GB Famílias: o **modo local saiu**. Quem usava a 0.1 com a biblioteca numa pasta passa ao servidor sozinho, com a
  pasta da biblioteca como pasta das famílias (tudo o que já tinha continua disponível).
- O aviso de versão nova dos três plugins usa a release única (`v*`).

### Corrigido
- GB Famílias: **Configurações → Entrar** dava erro ("Não é possível definir a propriedade Owner para uma Window que não
  tenha sido exibida antes"). O login abre por cima da própria janela de Configurações.
- GB Famílias: com limite de espaço, a limpeza podia apagar famílias que o usuário já tinha na pasta. Agora só apaga
  as que o próprio plugin baixou.

### Testes
- 168 testes xUnit do GB Famílias (eram 163), 74 do DWG Export, 51 do Material Studio, 12 em Rust.
- Teste dentro dos Revit 2025, 2026 e 2027 instalado pelo `.exe` único, com as verificações novas: login com a janela
  de andamento, família que o usuário já tinha em outra subpasta (usada sem login e sem baixar) e a limpeza do cache.

## DWG 0.1.1 e Material Studio 0.3.2

### Alterado
- **Um só botão "Sobre"** para todos os plugins Gestão BIM, no painel **Geral** (antes cada plugin tinha o seu). A janela
  mostra a versão, o aviso de versão nova e o diagnóstico de cada plugin instalado; a bolinha vermelha acende se qualquer
  um tiver versão nova. Testado nos Revit 2025, 2026 e 2027.
- **Instalador `.exe` novo** (o mesmo dos três plugins): confere o SHA-256 do pacote antes de instalar, não pede
  administrador e aceita `/quiet`. Substitui o do IExpress.

## Famílias 0.2.0

### Novo
- **O catálogo vai dentro do instalador** (previews, descrições e dados da busca por IA): a busca funciona sem internet
  já na primeira abertura. O **servidor só entrega os `.rfa`**: cada um é baixado quando você insere a família, um de
  cada vez, com barra de andamento, **Cancelar**, retomada (`Range`) e conferência de integridade (SHA-256 do
  catálogo). O que já foi baixado funciona sem internet.
- **Instalador `.exe`** (`GBFamilias-Setup-<versão>.exe`): confere o pacote (SHA-256), recusa instalar com o Revit
  aberto e instala em todos os Revit 2025, 2026 e 2027 encontrados. O `.zip` com `Instalar.bat` continua disponível.
- Pacote pequeno **`GBFamilias-Catalogo`** para atualizar só o catálogo (o instalador só troca se a versão for mais nova).
- **Pasta das famílias baixadas obrigatória**, de livre escolha (local ou de rede compartilhada: dois computadores
  baixando o mesmo arquivo não se atrapalham). Limite do cache em GB (nunca limpa pasta de rede).
- **Login** pelo navegador (OAuth 2.0 + PKCE, sem segredo no plugin); a sessão fica protegida pela DPAPI do Windows.
- **Atualização do catálogo pelo servidor (opcional, desligada: `catalog_sync`)**: assinada (Ed25519) e por delta; recusa
  assinatura que não confere, arquivo adulterado e versão mais antiga; nunca troca o banco em uso.
- Marca **✓ baixada** nos cartões, filtro **Somente baixadas**, botão **Baixar e inserir**, conta e versão do
  catálogo na barra de status.
- Contagem das facetas numa passada só: 5 vezes mais rápida (18 ms com 25 mil famílias).
- `gbfam`: `gen-key`, `export-catalog`, `verify-catalog`, `check-store`; `enrich` agora mostra tokens e custo.

### Alterado
- **Um só botão "Sobre"** para os três plugins Gestão BIM (painel **Geral**), em vez de um por plugin: a janela mostra a versão,
  o aviso de atualização e o diagnóstico de cada plugin instalado. Vale para o Material Studio e o DWG Export a
  partir da próxima versão de cada um (o código compartilhado está em `src/GBShared`).
- O pacote completo da biblioteca (1,4 GB) **deixou de ser publicado**: o acesso passa pelo servidor, com login e limites.
  Quem já usa a 0.1.0 continua no modo local, com as configurações que tinha.
- O código do motor `gbfam` passou a ficar no repositório (`tools/gbfam`); banco, modelos e segredos continuam de fora.
- O backend de arquivos é mantido separadamente do repositório público dos plugins.
- Revit 2025, 2026 e 2027 (sem mudança).

### Corrigido
- O catálogo levava os caminhos absolutos do computador do administrador; agora só caminhos relativos.
- O servidor entregava qualquer arquivo da pasta do catálogo a quem tinha login (inclusive o mapa interno); agora só o que o plugin usa.
- A biblioteca não abria sem a pasta de downloads; agora a pasta é pedida só ao baixar.
- O *pool* de conexões do SQLite mantinha o banco aberto depois de fechar e impedia a troca do catálogo no Windows.
- Cancelar um download enquanto ele esperava na fila deixava o contador de espera errado.

### Testes
- 163 testes xUnit (eram 70), 12 do catálogo em Rust e, no servidor, 42 em Go com `-race`; teste de ponta a ponta
  contra o servidor real (22 verificações) e da janela contra ele (28), com tokens JWT reais.

### Limitações
- Testado por dentro dos Revit 2025, 2026 e 2027 reais (27/27 em cada: baixar, carregar e posicionar, sem internet, sem
  login, Sobre único); a janela em si foi exercitada fora do Revit, então vale um uso manual curto antes de distribuir.
- Os modelos de IA pesam ~1 GB. Confira os direitos de redistribuição das famílias antes de compartilhar acesso.

## Famílias 0.1.0

### Novo
- **Plugin GB Famílias**: biblioteca de famílias do Revit na aba **Gestão BIM**. Busca por texto (sem acento, com
  pontuação por onde a palavra casou) e **busca por IA** que entende o sentido e aceita **imagens**; filtros por
  categoria (árvore com subcategorias), pasta de origem, ambiente, material, cor, estilo, versão e categoria do Revit,
  com contagens que acompanham os outros filtros; **favoritos, coleções e recentes**; detalhes com descrição,
  etiquetas e aviso de compatibilidade de versão; **inserir no projeto** com posicionamento.
- A IA roda no computador do usuário (CPU), em um processo filho (`gbfam serve`), sem enviar nada para fora. Se ela
  não estiver disponível, a busca por texto e os filtros continuam funcionando.
- Dois pacotes `.zip` com `Instalar.bat`: o plugin (com o motor de IA e os modelos, offline) e a biblioteca
  (banco + 3.368 famílias únicas).
- Mesma infraestrutura dos outros plugins: aba compartilhada, `Install.ps1` genérico, botão **Sobre** com aviso de
  versão nova, 70 testes xUnit.

### Limitações
- A camada do Revit (carregar e posicionar a família) não foi executada em um Revit real; a janela foi exercitada fora
  do Revit contra a biblioteca real.
- Os modelos de IA pesam ~1 GB.
- Sem instalador `.exe`: o IExpress travou com um payload desse tamanho.

## DWG 0.1.0

### Novo
- **Plugin GB DWG Export**: exporta folhas do Revit para **um só DWG, com um layout por folha no mesmo papel que a
  folha usa no Revit** (também model space e layout único, ou um arquivo por folha), e vistas para DWG/DXF, sem
  AutoCAD. Usa a configuração de exportação do projeto.
- A mesclagem usa o `cadcraft-cli` 0.20.1 original, embutido no instalador e conferido por SHA-256.
- Lista de folhas em ordem natural com busca, nomes de arquivo seguros, verificação do limite de 259 caracteres do
  caminho (com a Área de Trabalho como alternativa), confirmação antes de sobrescrever, relatório final com falhas e
  perdas avisadas pelo motor.
- Exportar e importar configurações (`.zip` com manifesto), botão **Sobre** com aviso de versão nova.
- O instalador (`Install.ps1`) agora instala qualquer plugin cujo `.addin` esteja no pacote e copia ferramentas
  compartilhadas para `%APPDATA%\GestaoBIM\Tools`.

## 0.3.1

### Novo
- **Instalador `.exe`** (`GBMaterialStudio-Setup-<versão>.exe`): dois cliques instalam em todos os Revit 2025, 2026
  e 2027 encontrados; recusa instalar com o Revit aberto. O `.zip` com `Instalar.bat` continua disponível.
- Documentação: guia do usuário, arquitetura do add-in nativo e processo de release em `docs/`.
- **Botão "Sobre" com aviso de atualização.** Mostra a versão instalada e consulta a última release no GitHub
  na hora; se houver versão nova, oferece "Baixar a nova versão" (abre a página da release).
- Ao abrir o Revit, o add-in faz essa consulta em segundo plano (no máximo uma vez por dia) e, se houver versão
  nova, mostra uma **bolinha vermelha** no botão. Sem internet, nada acontece.
  Para desligar a consulta automática: variável de ambiente `GB_MATERIAL_STUDIO_NO_UPDATE_CHECK=1`.

## 0.3.0

### Novo
- **Add-in nativo (C#/.NET).** O GB Material Studio agora é um add-in do Revit que não depende de pyRevit
  nem de Python. Um código-fonte, três compilações: Revit 2025, 2026 e 2027.
- Instalador `Instalar.bat`/`Desinstalar.bat` (sem Python) e pacote `.zip` com checksum SHA-256.
- Favoritos e biblioteca da edição pyRevit são copiados para `%APPDATA%\GestaoBIM\MaterialStudio` na primeira abertura.
- 41 testes xUnit para as regras puras e o banco de favoritos; CI compila as três versões.

### Observações
- O add-in não é assinado: o Revit pergunta na primeira vez, escolha "Sempre carregar".
- A edição pyRevit continua no repositório como legado.

## 0.2.0

### Alterado
- **Python 3.** A extensão migrou do IronPython 2.7 (fim de vida) para o motor CPython 3.12 do pyRevit.
  Todo botão começa com `#! python3`. Exige pyRevit 5 ou mais novo.
- Como o `pyrevit.forms` não existe no CPython, as janelas e diálogos agora usam `mt_wpf` e `mt_dialogs`
  (alerta, texto, arquivo, cor e lista com filtro).
- A DLL do cursor virou `GBCursorHook.dll` (`GestaoBim.Native.CursorHook`).
- `imp` foi trocado por `importlib` no carregador; o código de compatibilidade com Python 2 foi removido.

### Testes
- O guarda de sintaxe do IronPython 2.7 foi substituído por guardas do CPython: sem `pyrevit.forms`, sem
  `imp`, todo botão com `#! python3`, XAML bem formado e todos os módulos listados no carregador.

## 0.1.0

Primeira versão do repositório. A extensão passa a se chamar `GBMaterialStudio.extension` (antes
`ValberMaterialStudio.extension`).

### Novo
- **Biblioteca portátil:** favoritos são copiados para uma biblioteca (`.rvt` por versão do Revit) e
  transferem para qualquer projeto sem abrir o de origem. Pasta configurável em `gb-settings.json`.
- **Organizar materiais:** uso real por material, duplicados, exclusão de não usados e renomeação em lote.
- **Aplicar em tipo:** troca de material em camadas de tipos de parede, piso, cobertura e forro.
- **Editor fixo:** o editor numa janela que não bloqueia o Revit.
- Cursor do conta-gotas novo (32 bits, 3 tamanhos, contorno) e sem piscar.

### Corrigido
- Escolher um padrão de modelo no corte derrubava toda a etapa de gráficos; o corte agora só lista
  padrões de desenho.
- Aplicar o editor é uma única entrada de desfazer e é tudo ou nada, com o motivo da falha.
- Renomear com nome repetido ou vazio era ignorado sem aviso.
- Duplicar material nunca copiava a aparência.
- Escopos de edição de aparência ficavam abertos quando havia erro.
- Pintar, novo material, abrir favorito e editor de textura abriam janelas dentro do evento de outra.
- O botão Editar material e a pintura engoliam qualquer erro como se fosse Esc.
- Favoritos deixavam de ser reconhecidos ao mover ou renomear o projeto.
- O cache de pré-visualização de padrões nunca funcionava no Revit 2027 (`IntegerValue` removido).

### Testes
- Suíte pytest para as regras puras, as configurações e o banco de favoritos, mais um guarda de
  sintaxe do IronPython 2.7, executados no GitHub Actions.
