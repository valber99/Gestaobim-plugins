# GB Cotas e GB Render (IA)

Dois plugins da aba **Gestão BIM**, desde a 0.5.0, que vêm no instalador único junto com os outros. O **GB Cotas**
funciona sem IA. O **GB Render** precisa de um modelo de imagem para gerar o render, mas exporta as camadas sem IA. O
plano, as decisões e o que foi medido estão em [PLANO-GB-IA.md](PLANO-GB-IA.md).

## Guia do usuário

### Configurar a IA (painel IA → Configurar IA)

A janela é a mesma para os dois plugins. Você escolhe como pagar a IA:

- **Chave de API** (Gemini, Claude ou OpenAI). Fica guardada cifrada pelo Windows (DPAPI), em
  `%APPDATA%\GestaoBIM\Ai\keys.dat`, e só abre na sua conta deste computador.
- **Assinatura** (Claude Code, ChatGPT Codex ou Antigravity). O navegador abre para você entrar. Na primeira vez, a
  janela avisa que usar a assinatura fora do produto do provedor **pode ir contra os termos de uso dele** e levar ao
  bloqueio da conta. Só continua se você aceitar. A chave de API continua disponível como alternativa.
- **Conta Higgsfield** (só para as imagens do GB Render). O botão **Conectar conta Higgsfield** abre o navegador e você
  entra na sua conta em higgsfield.ai (OAuth do servidor MCP, sem chave de API e sem guardar a senha). O token fica
  cifrado neste usuário. Em *Gerar imagens*, escolha **Minha conta Higgsfield (MCP)** e o modelo. Pelo MCP **cada
  imagem desconta créditos**: os modelos de plano ilimitado do site não estão disponíveis por esse caminho.
  O render espera o trabalho terminar no MCP e confere o que veio: se a Higgsfield devolver uma das imagens de
  referência em vez do render, o plugin avisa em vez de salvar a imagem errada.
  **Atualizar saldo** mostra os créditos da conta.

Depois, escolha o **modelo de planejamento** (GB Cotas) e **quem gera a imagem** (GB Render): o gateway ou a sua conta
Higgsfield. Use **Testar conexão** para conferir o gateway. O planejamento e as imagens do gateway passam por um gateway
local, o CLIProxyAPI: roda só neste computador (`127.0.0.1`), com uma senha nova a cada sessão do Revit, e fecha junto
com o Revit. As imagens da conta Higgsfield não passam por ele.

### GB Cotas (painel IA → Cotar vista)

1. Abra uma **planta** (de piso, de forro, estrutural ou de área). Para cotar só uma parte, selecione as paredes antes.
2. Clique em **Cotar vista** (painel **IA**). A janela mostra o resumo da vista (faces, aberturas, eixos, pilares e
   ambientes), a **prévia desenhada** da planta com as cadeias planejadas e a lista de cadeias, com o número de segmentos
   de cada uma.
3. Escolha quem planeja:
   - **Cotar com regras**: offline e determinístico, com o perfil do escritório. Se o pedido citar ambientes pelo nome
     ("cote os banheiros por dentro"), o plugin cota por dentro os ambientes encontrados. Vale a palavra inteira, no
     singular ou no plural ("sala" casa com "salas", não com "salada"); a frase "padrão do escritório" não conta como o
     ambiente Escritório.
   - **Planejar com IA**: a IA escolhe as cadeias (inclusive de ambientes) e as **regras completam** os lados e níveis
     que ela deixou vazios. Ligar a IA nunca deixa o desenho com menos cadeias do que as regras sozinhas.
   A IA só escolhe referências da lista que o plugin montou. Uma cadeia com referência que não existe, com referências
   que não são paralelas ou com referência de fora do ambiente é recusada e aparece com o motivo.
4. Marque as cadeias que quer (a prévia desenha só as marcadas) e clique em **Criar cotas (N)**; o botão mostra quantas
   serão criadas e fica desligado sem nenhuma marcada. As que não couberam aparecem na lista com o motivo.

**Ambientes.** O plugin lê os ambientes do próprio Revit (`SpatialElement.GetBoundarySegments`), com as paredes e as
aberturas de cada um. A cadeia de ambiente é ancorada no retângulo do ambiente e desenhada **dentro** dele, uma em cada
direção: junto da parede de baixo (medindo x) e da parede da esquerda (medindo y). São três formas de escolher os
ambientes: selecionando-os no Revit antes de abrir a janela, citando o nome no pedido, ou deixando a IA escolher.

**Pilares.** Em planta estrutural (ou arquitetônica com pilares), as faces dos pilares entram como referência: dá para
cotar pilar a pilar, que é como o estrutural cota.

O que o plugin garante:

- As cotas são **nativas do Revit** e associadas às faces. Se a parede mudar, a cota acompanha.
- As linhas não se sobrepõem entre si nem a tags, textos ou cotas que já estavam na vista. Quando há colisão, a linha
  é afastada para fora (e, na cadeia de ambiente, para dentro do ambiente).
- Cada parede conta **uma vez** na cadeia intermediária: as duas faces da mesma parede não viram duas cotas de 15 cm.
- Tudo vira **uma operação só**: um Ctrl+Z desfaz.
- Cada cota é lida de volta depois de criada. Se o Revit medir algo diferente do plano, aquela cadeia é desfeita e
  aparece no aviso final.
- O relatório da última cotagem fica em `%APPDATA%\GestaoBIM\Cotas\autodim_audit.json`.

**Perfil de regras** (botão **Abrir regras…** na janela de cotas): um JSON em `%APPDATA%\GestaoBIM\Cotas\perfil-regras.json`,
com padrão baseado na NBR 6492. Nele ficam os afastamentos em mm de papel (primeira linha a 10 mm, linhas a cada
7 mm), a altura do texto, os lados com as três linhas e os lados só com a externa, a faixa da fachada, o afastamento
dentro do ambiente (`RoomOffsetPaperMm`) e o **tipo de cota** que as cotas criadas usam (`DimensionTypeName`, pelo nome
exato do tipo no projeto; vazio = o tipo padrão da vista). Se o arquivo tiver erro, o plugin diz qual. Apague o arquivo
para voltar ao padrão. Ao clicar em **Cotar com regras** ou **Planejar com IA**, o arquivo é relido automaticamente.

Modelo de imagem pela conta Antigravity: o padrão é o **Nano Banana 3** (`gemini-nano-banana-3`), que mantém melhor a
geometria e o resto da imagem ao editar. O gateway 8.1.19 (o mais novo) ainda não conhece esse modelo; o plugin grava a lista de modelos do
próprio gateway com ele acrescentado (`src/GBAi.Shared/Catalog/models-8.1.19.json` + `ModelCatalog.Extras`) e aponta o
`config.yaml` para ela. O gateway só mostra o modelo se a conta conectada o liberar. Ao trocar a versão do gateway, gere a
cópia nova da lista (ou deixe o plugin sem ela: com outra versão a cópia é ignorada).

Limitações:

- **Paredes-cortina** e paredes inclinadas em relação às demais ficam de fora. Uma planta só com paredes-cortina é
  recusada com esse motivo.
- **Núcleo de parede** (`UseWallCore`): a API do Revit só devolve as faces externas do `CompoundStructure`
  (`HostObjectUtils.GetSideFaces`); as faces do núcleo não são expostas. Com a opção ligada, o plugin usa o eixo quando
  consegue ler e avisa na janela; a cota cai na face do acabamento quando não consegue.
- Planta girada: as cotas seguem a direção da maior parte das paredes.
- **Cortes e elevações** ainda não são cotados: a cota vertical precisa de níveis e lajes, que o extrator não lê. O
  plugin recusa a vista e diz o motivo.
- Vínculos (RVT dentro do projeto) ainda não são cotados.

### GB Render (painel IA → Render com IA)

1. Abra uma **vista 3D**, perspectiva (câmera) ou isométrica, e enquadre nela o que quer renderizar (zoom e pan).
   O plugin usa **o que está na tela**: com "Recortar vista" ligado vale o contorno do recorte; com o recorte desligado
   vale o retângulo visível da janela aberta. Se a vista estiver afastada a ponto de mostrar o modelo inteiro, a janela
   do render avisa antes de gerar.
2. Escolha a qualidade: Rascunho 1K, Padrão 2K ou Alta 4K. Escreva o pedido, escolha o fundo (céu e entorno) e, em
   **Mais opções**, a pasta de saída (padrão: `Documentos\GestaoBIM\Render\<projeto>-<vista>-<data>`; precisa ser um
   caminho completo, como `C:\Renders`).
3. **Só as camadas** (sem IA): grava `clay.png`, `color_id.png` (uma cor por objeto), `depth.png` (profundidade em
   16 bits), `background.png` (céu, entorno e prédio), `clay_guide.png` (o guia com contornos), o `scene_manifest.json`
   (o que é cada cor: categoria, família, tipo, material, posição na tela) e o `render_bundle.zip` com tudo conferido.
4. **Gerar render com IA**: no modo **Fiel ao modelo do Revit** (padrão) envia só o guia com contornos e a lista de
   materiais; no modo avançado, as quatro camadas e o manifesto. A proporção das camadas segue a que o modelo escolhido
   aceita (Gemini: 16:9, 4:3, 21:9…; gpt-image: 1:1, 3:2, 2:3). O render (`render_<data>.png`) e o relatório
   `<imagem>.report.json` (modelo, hashes, nota de geometria, sem chave nem senha) ficam na pasta. O selo
   **Geometria preservada** aparece quando as bordas do render caem sobre os contornos do modelo (nota ≥ 55%).
5. **Editar um objeto do render**: após o primeiro render, escolha o objeto na lista — uma linha por tipo e material,
   com todos os elementos desse tipo juntos; objetos com menos de 0,05% da imagem ficam de fora — e descreva a mudança
   (por exemplo, "trocar o couro por tecido azul"). **Mostrar no 3D** seleciona e enquadra os elementos no Revit.
   Vai junto a máscara só desse objeto, feita com as mesmas camadas do render. A edição salva `edicao_<data>.png` sem
   apagar o render anterior; o plugin confere se a imagem mudou fora da máscara e se a geometria continuou no lugar.
   A edição precisa de um modelo com a mesma proporção do render (render no Gemini em 16:9 não pode ser editado no
   gpt-image, que só faz 3:2): nesse caso o plugin pede um render novo com o modelo da edição.

O que vai para fora: as imagens das camadas e o manifesto. Marque **Não enviar fabricante e modelo das famílias**
para tirar esses campos do manifesto. Nada é enviado sem você clicar em gerar ou editar.

Limitações:

- Vidros com mais de 50% de transparência não entram nas camadas: o modelo vê o que está atrás deles.
- O render é do modelo de imagem. As camadas prendem a geometria, mas um modelo pode deslocar detalhes.

## Arquitetura

```
src/GBAi.Shared      gateway (sobe, confere e para o CLIProxyAPI), cliente HTTP, configuracoes, DPAPI, logins OAuth,
                     conector Higgsfield por MCP (OAuth + PKCE, transporte JSON-RPC/SSE) e o roteador de imagens
src/GBAi.Revit       janela Configurar IA, painel IA e o botao unico (compilado dentro dos dois plugins)
src/GBCotas.Core     modelo, perfil de regras, validador do plano da IA, planejador por regras, solver de colisao
src/GBCotas          extrator de referencias e ambientes (API do Revit), gravacao das cotas, janela, previa, autoteste
src/GBRender.Core    camera, rasterizador com z-buffer, camadas, PNG, manifesto, pacote, prompts, conferencia da edicao
src/GBRender         extrator 3D (CustomExporter), janela, autoteste
```

- **A IA nunca vê coordenadas que possa mudar.** Ela recebe ids curtos (`r001`…) e devolve um plano JSON. O validador
  (`PlanValidator`) é a fronteira contra injeção de prompt: confere esquema, ids, direção e paralelismo. A geometria
  sai do solver, não da IA.
- **As camadas do render saem do rasterizador próprio**, não do `ExportImage`. Assim os quatro passes ficam alinhados
  pixel a pixel e a máscara não tem borda suavizada (cor que não existe no manifesto).
- **O gateway é travado.** O plugin só executa o `cli-proxy-api.exe` com o SHA-256 de `ProxyPin`. Ele gera o
  `config.yaml` a cada sessão e o confere antes de subir (`GatewayConfig.Verify`). Depois confere que o gateway
  responde 401 sem a senha. O processo fica num Job Object e morre com o Revit.

### Testes

| O quê | Como |
|---|---|
| Núcleos (sem Revit) | `dotnet test tests/GBAi.Shared.Tests`, `tests/GBCotas.Core.Tests`, `tests/GBRender.Core.Tests` |
| Conector Higgsfield (sem conta) | `GBAi.Shared.Tests`: vetor PKCE do RFC 7636, endereço de autorização, leitura do retorno, SSE com id e notificações, extração de URL/modelo/id e o roteamento gateway × conta |
| Gateway real | `GBAi.Shared.Tests` sobe o binário de `build/cache/cliproxy-x` se existir: 401/200/413, recusa na rede local, gerenciamento, ACL, dois gateways ao mesmo tempo, exe não aprovado |
| Dentro do Revit | `build/revit-selftest-ia.ps1 -Plugin Cotas\|Render -Year 2025 -Models a.rvt, b.rvt` (ver [RELEASE.md](RELEASE.md#3-testar-no-revit)) |

### Variáveis de ambiente

| Variável | Para quê |
|---|---|
| `GBAI_HOME` | Redireciona as pastas do gateway e das configurações (testes) |
| `GBAI_PROXY_EXE` | Outro caminho para o `cli-proxy-api.exe` (o SHA-256 continua exigido) |
| `GB_COTAS_HOME` | Outra pasta para o perfil de regras e o relatório |
| `GB_NO_UPDATE_CHECK` / `GB_AI_NO_UPDATE_CHECK` | Não consultar versão nova |
| `GB_COTAS_SELFTEST`, `GB_COTAS_SELFTEST_MODELS` | Autoteste das cotas no Revit |
| `GB_RENDER_SELFTEST`, `GB_RENDER_SELFTEST_MODELS` | Autoteste do render no Revit |
