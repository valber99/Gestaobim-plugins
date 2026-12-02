using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Gestaobim.Ai.Higgsfield;

namespace Gestaobim.Ai.Revit;

/// <summary>
/// "Configurar IA": interface em abas com contas de assinatura (OAuth), chaves de API, conta Higgsfield (MCP),
/// selecao explicita da origem das imagens (Gateway OAuth vs OpenAI API direta vs Higgsfield) e privacidade.
/// </summary>
public static class AiSettingsWindow
{
    private const string Title = "Gestão BIM — Configurar IA";

    private const string AutoImageModel = "(automático — o plugin escolhe)";
    private const string AutoOpenAiModel = "(automático — gpt-image-2)";
    private const string AutoHiggsfieldModel = "(automático — nano_banana_pro)";

    public const string HiggsfieldNote =
        "Conectar a sua conta Higgsfield usa o login do próprio site (OAuth do servidor MCP) e o plugin passa a gerar imagens " +
        "com os créditos dessa conta. Cada imagem desconta créditos: pelo MCP não existem os modelos de plano ilimitado do site.\n\n" +
        "Abrir o navegador e conectar agora?";

    public const string OAuthRisk =
        "Conectar uma ASSINATURA (Claude, ChatGPT, Antigravity) usa o login dela fora do aplicativo oficial. Os termos dessas assinaturas, em geral, " +
        "limitam o uso aos produtos do próprio fornecedor, e a conta pode ser bloqueada. Quem prefere não arriscar pode usar uma chave de API.\n\n" +
        "Continuar e conectar a conta?";

    public const string PrivacyNote =
        "Os planos de cota enviam o resumo da vista (nomes de famílias e posições) e o render envia as imagens do projeto e o manifesto " +
        "(famílias, fabricantes e materiais) ao provedor escolhido.";

    public static void ShowDialog()
    {
        var settings = AiSettings.Load();
        using var windowCts = new CancellationTokenSource();
        var closed = false;
        var busy = false;
        var loadedGatewayModels = new List<string>();
        var higgsBalance = "";

        // ---- Barra de resumo no topo (3 pills sempre visiveis)
        static (Border Pill, TextBlock Label) MakePill()
        {
            var tb = new TextBlock { FontSize = 11.5, FontWeight = FontWeights.SemiBold, Foreground = AiUi.MutedFg };
            var pill = new Border
            {
                Background = Brushes.White,
                BorderBrush = AiUi.CardBorder,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(12),
                Padding = new Thickness(10, 4, 10, 4),
                Margin = new Thickness(0, 0, 8, 4),
                Child = tb,
            };
            return (pill, tb);
        }

        static void StylePill(Border pill, TextBlock label, string text, bool active)
        {
            label.Text = text;
            pill.Background = active ? AiUi.OkBg : Brushes.White;
            pill.BorderBrush = active ? AiUi.OkFg : AiUi.CardBorder;
            label.Foreground = active ? AiUi.OkFg : AiUi.MutedFg;
        }

        var (oauthPill, oauthPillText) = MakePill();
        var (keysPill, keysPillText) = MakePill();
        var (hfPill, hfPillText) = MakePill();
        var summaryBar = new WrapPanel { Margin = new Thickness(16, 10, 16, 4) };
        summaryBar.Children.Add(oauthPill);
        summaryBar.Children.Add(keysPill);
        summaryBar.Children.Add(hfPill);

        var (statusBox, statusText, statusBar) = AiUi.StatusBanner();
        statusBox.Margin = new Thickness(16, 4, 16, 8);

        // ---- Controles compartilhados entre abas e handlers
        var accounts = new ListBox
        {
            Height = 76,
            BorderBrush = AiUi.SecondaryBorder,
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4),
        };
        var loginButtons = new List<Button>();
        var disconnect = AiUi.SecondaryButton("Desconectar");
        disconnect.Margin = new Thickness(0, 0, 0, 4);
        disconnect.ToolTip = "Remove o token local da conta OAuth selecionada acima";

        var test = AiUi.SecondaryButton("Testar conexão e atualizar modelos");
        var save = AiUi.PrimaryButton("Salvar", isDefault: true);
        save.Width = 100;
        save.Margin = new Thickness(0, 0, 8, 0);
        var close = AiUi.SecondaryButton("Fechar", isCancel: true);
        close.Width = 90;

        var keyBoxes = new Dictionary<string, PasswordBox>(StringComparer.OrdinalIgnoreCase);
        var keyBadges = new Dictionary<string, TextBlock>(StringComparer.OrdinalIgnoreCase);

        var planBox = new ComboBox { IsEditable = true, Text = settings.PlanModel, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 2, 0, 4) };
        var imageBox = new ComboBox { IsEditable = true, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 4, 0, 4) };
        imageBox.Items.Add(AutoImageModel);
        imageBox.Text = string.IsNullOrWhiteSpace(settings.ImageModel) ? AutoImageModel : settings.ImageModel;

        var openAiImageBox = new ComboBox { IsEditable = true, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 4, 0, 4) };
        openAiImageBox.Items.Add(AutoOpenAiModel);
        foreach (var known in AiSettings.KnownOpenAiImageModels) openAiImageBox.Items.Add(known);
        openAiImageBox.Text = string.IsNullOrWhiteSpace(settings.OpenAiImageModel) ? AutoOpenAiModel : settings.OpenAiImageModel;

        var higgsBox = new ComboBox { IsEditable = true, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 4, 0, 4) };
        higgsBox.Items.Add(AutoHiggsfieldModel);
        foreach (var known in HiggsfieldClient.KnownImageModels) higgsBox.Items.Add(known);
        higgsBox.Text = string.IsNullOrWhiteSpace(settings.HiggsfieldModel) ? AutoHiggsfieldModel : settings.HiggsfieldModel;

        var modelSourceCaption = new TextBlock { Foreground = AiUi.TitleFg, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 8, 0, 0) };
        var openAiDualNotice = new Border
        {
            Background = AiUi.InfoBg,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 6, 10, 6),
            Margin = new Thickness(0, 6, 0, 4),
            Visibility = Visibility.Collapsed,
            Child = new TextBlock
            {
                Text = "Você tem tanto uma conta ChatGPT Codex (OAuth) quanto uma chave de API OpenAI configurada. Escolha acima qual origem usar para imagens (para modelos gpt-image-2 / gpt-image-1, prefira \"OpenAI API direta\").",
                FontSize = 11.5,
                Foreground = AiUi.InfoFg,
                TextWrapping = TextWrapping.Wrap,
            },
        };
        var imageModelWarn = new TextBlock
        {
            Foreground = AiUi.WarnFg,
            Background = AiUi.WarnBg,
            Padding = new Thickness(8, 5, 8, 5),
            FontSize = 11.5,
            TextWrapping = TextWrapping.Wrap,
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(0, 4, 0, 0),
        };

        var higgsStatus = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = AiUi.MutedFg, FontSize = 12, Margin = new Thickness(0, 0, 0, 8) };
        var connectHiggsfield = AiUi.SecondaryButton("Conectar Higgsfield");
        connectHiggsfield.Margin = new Thickness(0, 0, 8, 0);
        var refreshHiggsfield = AiUi.SecondaryButton("Atualizar saldo");
        refreshHiggsfield.Margin = new Thickness(0, 0, 8, 0);
        var disconnectHiggsfield = AiUi.SecondaryButton("Desconectar");

        var providerGateway = new RadioButton
        {
            GroupName = "imageProvider",
            IsChecked = !settings.UsesHiggsfield && !settings.UsesOpenAiDirect,
            Foreground = AiUi.TitleFg,
            Margin = new Thickness(0, 2, 0, 4),
        };
        var providerOpenAi = new RadioButton
        {
            GroupName = "imageProvider",
            IsChecked = settings.UsesOpenAiDirect,
            Foreground = AiUi.TitleFg,
            Margin = new Thickness(0, 2, 0, 4),
        };
        var providerHiggsfield = new RadioButton
        {
            GroupName = "imageProvider",
            IsChecked = settings.UsesHiggsfield,
            Foreground = AiUi.TitleFg,
            Margin = new Thickness(0, 2, 0, 4),
        };

        static string FormatAccountLabel(string rawName)
        {
            if (rawName.StartsWith("antigravity-", StringComparison.OrdinalIgnoreCase))
                return "Antigravity (Gemini)  ·  " + rawName["antigravity-".Length..];
            if (rawName.StartsWith("codex-", StringComparison.OrdinalIgnoreCase))
                return "ChatGPT Codex (OAuth)  ·  " + rawName["codex-".Length..];
            if (rawName.StartsWith("claude-", StringComparison.OrdinalIgnoreCase))
                return "Claude Code (OAuth)  ·  " + rawName["claude-".Length..];
            return rawName;
        }

        bool HasCodexOAuth() => OAuthLogin.ConnectedAccounts().Any(a => a.StartsWith("codex", StringComparison.OrdinalIgnoreCase));

        void UpdateSummaryAndRadioLabels()
        {
            var oauth = OAuthLogin.ConnectedAccounts();
            var keys = settings.ProviderKeys().Select(k => AiSettings.ProviderDisplayName(k.Provider)).ToList();
            var hf = HiggsfieldAuth.Current;
            var hasOpenAiKey = settings.HasKey("codex");
            var hfConnected = hf is { HasTokens: true };

            StylePill(oauthPill, oauthPillText, oauth.Count > 0 ? $"● OAuth: {oauth.Count} conta(s)" : "OAuth: nenhuma", oauth.Count > 0);
            StylePill(keysPill, keysPillText, keys.Count > 0 ? $"● APIs: {string.Join(", ", keys)}" : "APIs: nenhuma", keys.Count > 0);
            StylePill(hfPill, hfPillText, hfConnected ? $"● Higgsfield: {hf!.Label}" : "Higgsfield: desconectada", hfConnected);

            providerGateway.Content = oauth.Count > 0
                ? $"Gateway local — Contas OAuth ({oauth.Count} conectada(s)) / APIs"
                : "Gateway local — Contas OAuth / Chaves de API";
            providerOpenAi.Content = hasOpenAiKey
                ? "OpenAI API direta — usar chave de API OpenAI (● configurada)"
                : "OpenAI API direta — usar chave de API OpenAI (não configurada)";
            providerHiggsfield.Content = hfConnected
                ? $"Minha conta Higgsfield (MCP — ● {hf!.Label})"
                : "Minha conta Higgsfield (MCP — não conectada)";

            openAiDualNotice.Visibility = HasCodexOAuth() && hasOpenAiKey ? Visibility.Visible : Visibility.Collapsed;
        }

        void RefreshAccounts()
        {
            accounts.Items.Clear();
            foreach (var account in OAuthLogin.ConnectedAccounts())
                accounts.Items.Add(new ListBoxItem { Content = FormatAccountLabel(account), Tag = account });
            if (accounts.Items.Count == 0)
                accounts.Items.Add(new ListBoxItem { Content = "(nenhuma conta conectada)", IsEnabled = false });
            UpdateSummaryAndRadioLabels();
        }

        void UpdateImageWarning()
        {
            if (providerHiggsfield.IsChecked == true)
            {
                if (!HiggsfieldAuth.IsConnected)
                {
                    imageModelWarn.Text = "Atenção: a conta Higgsfield ainda não está conectada. Conecte na aba \"Contas e APIs\" ou troque o provedor acima.";
                    imageModelWarn.Visibility = Visibility.Visible;
                }
                else
                {
                    imageModelWarn.Visibility = Visibility.Collapsed;
                }
                return;
            }
            if (providerOpenAi.IsChecked == true)
            {
                if (!settings.HasKey("codex"))
                {
                    imageModelWarn.Text = "Atenção: informe a sua chave de API da OpenAI na aba \"Contas e APIs\" para usar a OpenAI API direta.";
                    imageModelWarn.Visibility = Visibility.Visible;
                    return;
                }
                var chosenOa = openAiImageBox.Text.Trim();
                if (chosenOa.Length > 0 && chosenOa != AutoOpenAiModel && chosenOa.StartsWith("dall-e-3", StringComparison.OrdinalIgnoreCase))
                {
                    imageModelWarn.Text = "Atenção: dall-e-3 não aceita as camadas de referência do Revit. Prefira gpt-image-2 ou gpt-image-1.";
                    imageModelWarn.Visibility = Visibility.Visible;
                    return;
                }
                imageModelWarn.Visibility = Visibility.Collapsed;
                return;
            }
            var chosen = imageBox.Text.Trim();
            if (chosen.Length == 0 || chosen == AutoImageModel)
            {
                imageModelWarn.Visibility = Visibility.Collapsed;
                return;
            }
            var warning = AiSettings.ImageModelWarning(chosen, loadedGatewayModels.Count > 0 ? loadedGatewayModels : null, hasOpenAiKey: false);
            if (warning is not null)
            {
                imageModelWarn.Text = "Atenção: " + warning;
                imageModelWarn.Visibility = Visibility.Visible;
            }
            else
            {
                imageModelWarn.Visibility = Visibility.Collapsed;
            }
        }

        void UpdateProviderUi()
        {
            var viaHiggsfield = providerHiggsfield.IsChecked == true;
            var viaOpenAi = providerOpenAi.IsChecked == true;
            imageBox.Visibility = !viaHiggsfield && !viaOpenAi ? Visibility.Visible : Visibility.Collapsed;
            openAiImageBox.Visibility = viaOpenAi ? Visibility.Visible : Visibility.Collapsed;
            higgsBox.Visibility = viaHiggsfield ? Visibility.Visible : Visibility.Collapsed;
            modelSourceCaption.Text = viaHiggsfield
                ? "Modelo da conta Higgsfield"
                : viaOpenAi
                    ? "Modelo da OpenAI API direta"
                    : "Modelo do Gateway local";
            UpdateImageWarning();
        }

        void ShowHiggsfieldStatus()
        {
            var session = HiggsfieldAuth.Current;
            var connected = session is not null && session.HasTokens;
            connectHiggsfield.IsEnabled = !busy;
            refreshHiggsfield.IsEnabled = !busy && connected;
            disconnectHiggsfield.IsEnabled = !busy && connected;
            connectHiggsfield.Content = connected ? "Reconectar" : "Conectar Higgsfield";
            higgsStatus.Text = connected
                ? "Conectada como " + session!.Label
                  + (string.IsNullOrWhiteSpace(session.Plan) ? "" : " · " + session.Plan)
                  + (higgsBalance.Length == 0 ? "" : " · " + higgsBalance.Replace("\n", " · "))
                : "Nenhuma conta Higgsfield conectada (OAuth MCP — cada imagem desconta créditos da conta).";
            UpdateSummaryAndRadioLabels();
        }

        void SetBusy(bool value)
        {
            busy = value;
            foreach (var b in loginButtons) b.IsEnabled = !value;
            disconnect.IsEnabled = !value;
            test.IsEnabled = !value;
            save.IsEnabled = !value;
            ShowHiggsfieldStatus();
        }

        void PopulateModels(IReadOnlyList<ModelInfo> modelInfos)
        {
            var models = modelInfos.Select(m => m.Id).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            loadedGatewayModels.Clear();
            loadedGatewayModels.AddRange(models);

            var prevPlan = planBox.Text;
            var prevImg = imageBox.Text;
            planBox.Items.Clear();
            imageBox.Items.Clear();
            foreach (var m in models.OrderBy(m => m, StringComparer.OrdinalIgnoreCase)) planBox.Items.Add(m);

            var imageModels = models.Where(AiUi.LooksLikeImageModel)
                                    .OrderByDescending(m => m.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                                    .ThenByDescending(m => !AiSettings.IsTextToImageOnly(m))
                                    .ThenByDescending(m => m.Contains("pro", StringComparison.OrdinalIgnoreCase))
                                    .ThenBy(m => m, StringComparer.OrdinalIgnoreCase)
                                    .ToList();
            imageBox.Items.Add(AutoImageModel);
            foreach (var m in imageModels) imageBox.Items.Add(m);

            planBox.Text = prevPlan;
            var keepPrevious = prevImg.Length > 0
                               && (prevImg == AutoImageModel
                                   || imageModels.Contains(prevImg, StringComparer.OrdinalIgnoreCase)
                                   || AiUi.LooksLikeImageModel(prevImg));
            imageBox.Text = keepPrevious ? prevImg : AutoImageModel;
            imageBox.ToolTip = imageModels.Count == 0
                ? "Nenhum modelo de imagem apareceu no gateway. Conecte uma conta Gemini/Antigravity ou use OpenAI API direta / Higgsfield."
                : $"{imageModels.Count} modelo(s) de imagem no gateway: {string.Join(", ", imageModels.Take(6))}{(imageModels.Count > 6 ? "…" : "")}";
            UpdateImageWarning();
        }

        // =========================================================================
        // ABA 1: CONTAS E APIS
        // =========================================================================
        var tabAccountsContent = new StackPanel { Margin = new Thickness(12, 10, 12, 10) };

        // Card 1.1: Contas OAuth
        var oauthPanel = new StackPanel();
        oauthPanel.Children.Add(accounts);
        var loginDock = new DockPanel { Margin = new Thickness(0, 8, 0, 0) };
        var connectWrap = new WrapPanel();
        foreach (var provider in OAuthLogin.Providers)
        {
            var shortLabel = provider.Id switch { "claude" => "Claude", "codex" => "Codex", _ => "Antigravity" };
            var button = AiUi.SecondaryButton("+ " + shortLabel);
            button.ToolTip = "Conectar " + provider.Name;
            button.Margin = new Thickness(0, 0, 6, 4);
            var captured = provider;
            button.Click += async (_, _) =>
            {
                if (busy || closed) return;
                if (!settings.OAuthRiskAcknowledged)
                {
                    if (!Dialogs.Alert(OAuthRisk, Title, ask: true)) return;
                    settings.OAuthRiskAcknowledged = true;
                    settings.Save();
                }
                SetBusy(true);
                AiUi.SetStatus(statusBox, statusText, statusBar, $"Abrindo o navegador para entrar em {captured.Name}. Conclua o login lá (até 5 min)…", StatusKind.Info, busy: true);
                try
                {
                    var (added, _, output) = await OAuthLogin.LoginAsync(captured, TimeSpan.FromMinutes(5), windowCts.Token);
                    if (closed) return;
                    RefreshAccounts();
                    if (added)
                    {
                        AiUi.SetStatus(statusBox, statusText, statusBar, "Conta conectada! Reiniciando o gateway e carregando modelos…", StatusKind.Info, busy: true);
                        var endpoint = await GatewayHost.RestartAsync(settings.ProviderKeys(), windowCts.Token);
                        using var client = new AiClient(endpoint);
                        var models = await client.ListModelInfosAsync(windowCts.Token);
                        if (closed) return;
                        PopulateModels(models);
                        AiUi.SetStatus(statusBox, statusText, statusBar, $"Conta conectada com sucesso ({models.Count} modelos disponíveis).", StatusKind.Ok);
                    }
                    else
                    {
                        AiUi.SetStatus(statusBox, statusText, statusBar,
                            "Nenhuma conta nova apareceu." + (string.IsNullOrWhiteSpace(output) ? "" : " " + Redactor.Shorten(output.Trim(), 300)),
                            StatusKind.Warn);
                    }
                }
                catch (OperationCanceledException) { }
                catch (Exception error)
                {
                    if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, error.Message, StatusKind.Error);
                }
                finally
                {
                    if (!closed) SetBusy(false);
                }
            };
            loginButtons.Add(button);
            connectWrap.Children.Add(button);
        }
        DockPanel.SetDock(disconnect, Dock.Right);
        loginDock.Children.Add(disconnect);
        loginDock.Children.Add(connectWrap);
        oauthPanel.Children.Add(loginDock);
        oauthPanel.Children.Add(AiUi.Note("Tokens OAuth ficam salvos apenas na sua pasta de usuário (%LOCALAPPDATA%\\GestaoBIM\\gbai\\auth)."));
        tabAccountsContent.Children.Add(AiUi.Card("Contas de assinatura (OAuth)", oauthPanel));

        // Card 1.2: Chaves de API
        var keysPanel = new StackPanel();
        foreach (var (id, label) in new[] { ("gemini", "Google Gemini (AI Studio)"), ("claude", "Anthropic (Claude)"), ("codex", "OpenAI") })
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 6) };
            var name = new TextBlock { Text = label, Width = 180, VerticalAlignment = VerticalAlignment.Center, Foreground = AiUi.TitleFg };
            var configured = new TextBlock
            {
                Text = settings.HasKey(id) ? "● configurada" : "não configurada",
                Width = 105,
                Foreground = settings.HasKey(id) ? AiUi.OkFg : AiUi.MutedFg,
                VerticalAlignment = VerticalAlignment.Center,
                TextAlignment = TextAlignment.Right,
                FontSize = 12,
            };
            keyBadges[id] = configured;
            DockPanel.SetDock(name, Dock.Left);
            DockPanel.SetDock(configured, Dock.Right);
            var box = new PasswordBox { Padding = new Thickness(6, 4, 6, 4), BorderBrush = AiUi.SecondaryBorder, ToolTip = "Cole a chave nova aqui. Em branco = manter; digite '-' para apagar." };
            keyBoxes[id] = box;
            row.Children.Add(name);
            row.Children.Add(configured);
            row.Children.Add(box);
            keysPanel.Children.Add(row);
        }
        keysPanel.Children.Add(AiUi.Note("Cifradas com DPAPI do Windows (só este usuário). Deixe em branco para manter; digite '-' para apagar."));
        tabAccountsContent.Children.Add(AiUi.Card("Chaves de API", keysPanel));

        // Card 1.3: Conta Higgsfield (MCP)
        var higgsPanel = new StackPanel();
        higgsPanel.Children.Add(higgsStatus);
        var higgsButtons = new WrapPanel();
        higgsButtons.Children.Add(connectHiggsfield);
        higgsButtons.Children.Add(refreshHiggsfield);
        higgsButtons.Children.Add(disconnectHiggsfield);
        higgsPanel.Children.Add(higgsButtons);
        tabAccountsContent.Children.Add(AiUi.Card("Conta Higgsfield (MCP)", higgsPanel, new Thickness(0)));

        // =========================================================================
        // ABA 2: MODELOS E PRIVACIDADE
        // =========================================================================
        var tabModelsContent = new StackPanel { Margin = new Thickness(12, 10, 12, 10) };

        var renderModelPanel = new StackPanel();
        renderModelPanel.Children.Add(new TextBlock { Text = "Origem das imagens (escolha entre conta ou chave de API)", Foreground = AiUi.TitleFg, FontSize = 12, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 4) });
        renderModelPanel.Children.Add(providerGateway);
        renderModelPanel.Children.Add(providerOpenAi);
        renderModelPanel.Children.Add(providerHiggsfield);
        renderModelPanel.Children.Add(openAiDualNotice);
        renderModelPanel.Children.Add(modelSourceCaption);
        renderModelPanel.Children.Add(imageBox);
        renderModelPanel.Children.Add(openAiImageBox);
        renderModelPanel.Children.Add(higgsBox);
        renderModelPanel.Children.Add(imageModelWarn);
        renderModelPanel.Children.Add(AiUi.Note("Você também pode alternar rapidamente o provedor e o modelo direto na janela do GB Render."));
        tabModelsContent.Children.Add(AiUi.Card("Gerar imagens (GB Render)", renderModelPanel));

        var planModelPanel = new StackPanel();
        planModelPanel.Children.Add(planBox);
        planModelPanel.Children.Add(AiUi.Note("Deixe em branco para o plugin escolher automaticamente o melhor modelo de texto disponível no gateway."));
        tabModelsContent.Children.Add(AiUi.Card("Planejar cotas (GB Cotas — texto)", planModelPanel));

        var privPanel = new StackPanel();
        var strip = new CheckBox
        {
            Content = new TextBlock { Text = "Não enviar fabricante e modelo das famílias no render", TextWrapping = TextWrapping.Wrap },
            HorizontalContentAlignment = HorizontalAlignment.Stretch,
            IsChecked = settings.StripManufacturers,
            Foreground = AiUi.TitleFg,
        };
        privPanel.Children.Add(strip);
        privPanel.Children.Add(AiUi.Note(PrivacyNote));
        tabModelsContent.Children.Add(AiUi.Card("Privacidade", privPanel, new Thickness(0)));

        // ---- TabControl
        var tabs = new TabControl
        {
            Margin = new Thickness(14, 4, 14, 0),
            Background = AiUi.WindowBg,
            BorderBrush = AiUi.CardBorder,
        };
        tabs.Items.Add(new TabItem
        {
            Header = "  Contas e APIs  ",
            Content = new ScrollViewer { Content = tabAccountsContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        });
        tabs.Items.Add(new TabItem
        {
            Header = "  Modelos e Privacidade  ",
            Content = new ScrollViewer { Content = tabModelsContent, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled },
        });

        // ---- Eventos dos controles
        RefreshAccounts();
        ShowHiggsfieldStatus();
        UpdateProviderUi();

        providerGateway.Checked += (_, _) => UpdateProviderUi();
        providerOpenAi.Checked += (_, _) => UpdateProviderUi();
        providerHiggsfield.Checked += (_, _) => UpdateProviderUi();
        imageBox.SelectionChanged += (_, _) => UpdateImageWarning();
        imageBox.LostFocus += (_, _) => UpdateImageWarning();
        imageBox.AddHandler(System.Windows.Controls.Primitives.TextBoxBase.TextChangedEvent, new TextChangedEventHandler((_, _) => UpdateImageWarning()));
        openAiImageBox.SelectionChanged += (_, _) => UpdateImageWarning();
        openAiImageBox.LostFocus += (_, _) => UpdateImageWarning();

        disconnect.Click += async (_, _) =>
        {
            if (busy || closed) return;
            if (accounts.SelectedItem is not ListBoxItem { Tag: string name }) return;
            if (!Dialogs.Alert($"Desconectar \"{name}\"? Para usar de novo será preciso entrar outra vez.", Title, ask: true)) return;
            SetBusy(true);
            try
            {
                OAuthLogin.Disconnect(name);
                RefreshAccounts();
                AiUi.SetStatus(statusBox, statusText, statusBar, $"\"{name}\" desconectada. Reiniciando o gateway…", StatusKind.Info, busy: true);
                await GatewayHost.RestartAsync(settings.ProviderKeys(), windowCts.Token);
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, $"\"{name}\" desconectada.", StatusKind.Ok);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, error.Message, StatusKind.Error);
            }
            finally
            {
                if (!closed) SetBusy(false);
            }
        };

        async Task LoadHiggsfieldAccountAsync()
        {
            try
            {
                using var higgsfield = HiggsfieldClient.Create(PluginVersion());
                higgsBalance = await higgsfield.BalanceAsync(windowCts.Token);
                var models = await higgsfield.ImageModelsAsync(windowCts.Token);
                if (!closed && models.Count > 0)
                {
                    var current = higgsBox.Text;
                    higgsBox.Items.Clear();
                    higgsBox.Items.Add(AutoHiggsfieldModel);
                    foreach (var model in models) higgsBox.Items.Add(model);
                    higgsBox.Text = string.IsNullOrWhiteSpace(current) ? AutoHiggsfieldModel : current;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception error)
            {
                higgsBalance = "Saldo indisponível agora: " + error.Message;
            }
            if (!closed) ShowHiggsfieldStatus();
        }

        connectHiggsfield.Click += async (_, _) =>
        {
            if (busy || closed) return;
            if (!Dialogs.Alert(HiggsfieldNote, Title, ask: true)) return;
            SetBusy(true);
            AiUi.SetStatus(statusBox, statusText, statusBar, "Abrindo o navegador para entrar na sua conta Higgsfield. Conclua o login lá (até 5 min)…", StatusKind.Info, busy: true);
            try
            {
                var session = await HiggsfieldAuth.LoginAsync(TimeSpan.FromMinutes(5), windowCts.Token);
                if (closed) return;
                providerHiggsfield.IsChecked = true;
                higgsBalance = "";
                ShowHiggsfieldStatus();
                AiUi.SetStatus(statusBox, statusText, statusBar, "Conta Higgsfield conectada (" + session.Label + "). Lendo o saldo…", StatusKind.Info, busy: true);
                await LoadHiggsfieldAccountAsync();
                if (closed) return;
                AiUi.SetStatus(statusBox, statusText, statusBar, "Conta Higgsfield conectada: o render pode gerar imagens com os créditos dela.", StatusKind.Ok);
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, error.Message, StatusKind.Error);
            }
            finally
            {
                if (!closed) SetBusy(false);
            }
        };

        refreshHiggsfield.Click += async (_, _) =>
        {
            if (busy || closed) return;
            SetBusy(true);
            AiUi.SetStatus(statusBox, statusText, statusBar, "Consultando o saldo da conta Higgsfield…", StatusKind.Info, busy: true);
            await LoadHiggsfieldAccountAsync();
            if (closed) return;
            SetBusy(false);
            AiUi.SetStatus(statusBox, statusText, statusBar, higgsBalance.Length > 0 ? higgsBalance : "A Higgsfield não informou o saldo agora.", StatusKind.Info);
        };

        disconnectHiggsfield.Click += (_, _) =>
        {
            if (busy || closed) return;
            if (!Dialogs.Alert("Desconectar a conta Higgsfield deste usuário? O token salvo é apagado.", Title, ask: true)) return;
            HiggsfieldAuth.Disconnect();
            higgsBalance = "";
            ShowHiggsfieldStatus();
            UpdateImageWarning();
            AiUi.SetStatus(statusBox, statusText, statusBar, "Conta Higgsfield desconectada.", StatusKind.Ok);
        };

        // ---- Rodape
        var footerDock = new DockPanel { Margin = new Thickness(16, 10, 16, 10) };
        DockPanel.SetDock(test, Dock.Left);
        var rightBtns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        rightBtns.Children.Add(save);
        rightBtns.Children.Add(close);
        DockPanel.SetDock(rightBtns, Dock.Right);
        footerDock.Children.Add(test);
        footerDock.Children.Add(rightBtns);

        var footer = new Border
        {
            Background = Brushes.White,
            BorderBrush = AiUi.CardBorder,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Child = footerDock,
        };

        var mainDock = new DockPanel { Background = AiUi.WindowBg };
        var header = AiUi.Header("Configurar IA", "Gerencie contas OAuth, chaves de API, Higgsfield e escolha qual origem usar em GB Cotas e GB Render");
        DockPanel.SetDock(header, Dock.Top);
        DockPanel.SetDock(summaryBar, Dock.Top);
        DockPanel.SetDock(footer, Dock.Bottom);
        DockPanel.SetDock(statusBox, Dock.Bottom);
        mainDock.Children.Add(header);
        mainDock.Children.Add(summaryBar);
        mainDock.Children.Add(footer);
        mainDock.Children.Add(statusBox);
        mainDock.Children.Add(tabs);

        var window = new Window
        {
            Title = Title,
            Content = mainDock,
            Width = 680,
            Height = 680,
            MinWidth = 600,
            MinHeight = 560,
            ResizeMode = ResizeMode.CanResizeWithGrip,
            ShowInTaskbar = true,
            WindowStartupLocation = WindowStartupLocation.CenterScreen,
            FontFamily = new FontFamily("Segoe UI"),
            FontSize = 13,
            Background = AiUi.WindowBg,
        };
        Dialogs.Attach(window);

        window.Closed += (_, _) =>
        {
            closed = true;
            try { windowCts.Cancel(); } catch { }
        };

        async Task RefreshModelsAsync(bool restartGateway)
        {
            if (busy || closed) return;
            SetBusy(true);
            AiUi.SetStatus(statusBox, statusText, statusBar, restartGateway ? "Reiniciando o gateway e testando conexão…" : "Carregando modelos disponíveis…", StatusKind.Info, busy: true);
            try
            {
                if (restartGateway)
                {
                    ApplyKeys(settings, keyBoxes, keyBadges);
                    settings.Save();
                    UpdateSummaryAndRadioLabels();
                }
                var endpoint = restartGateway
                    ? await GatewayHost.RestartAsync(settings.ProviderKeys(), windowCts.Token)
                    : await GatewayHost.EnsureStartedAsync(settings.ProviderKeys(), windowCts.Token);
                using var client = new AiClient(endpoint);
                var health = await GatewayHost.CheckHealthAsync(endpoint, windowCts.Token);
                var models = await client.ListModelInfosAsync(windowCts.Token);
                if (closed) return;
                PopulateModels(models);
                var imgModels = models.Select(m => m.Id).Where(AiUi.LooksLikeImageModel).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                if (models.Count > 0)
                {
                    var imgSummary = imgModels.Count > 0
                        ? $"{imgModels.Count} de imagem: {string.Join(", ", imgModels.Take(4))}{(imgModels.Count > 4 ? "…" : "")}"
                        : "nenhum de imagem";
                    AiUi.SetStatus(statusBox, statusText, statusBar,
                        $"Gateway ativo em 127.0.0.1:{health.Port} — {models.Count} modelos ({imgSummary}).",
                        imgModels.Count > 0 ? StatusKind.Ok : StatusKind.Warn);
                }
                else
                {
                    AiUi.SetStatus(statusBox, statusText, statusBar,
                        "Gateway ativo, mas sem modelos: conecte uma conta OAuth ou informe uma chave de API.",
                        StatusKind.Warn);
                }
            }
            catch (OperationCanceledException) { }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, error.Message, StatusKind.Error);
            }
            finally
            {
                if (!closed) SetBusy(false);
            }
        }

        test.Click += async (_, _) => await RefreshModelsAsync(restartGateway: true);

        window.Loaded += async (_, _) =>
        {
            if (OAuthLogin.ConnectedAccounts().Count > 0 || settings.ProviderKeys().Count > 0)
                await RefreshModelsAsync(restartGateway: false);
            if (HiggsfieldAuth.IsConnected) await LoadHiggsfieldAccountAsync();
        };

        save.Click += async (_, _) =>
        {
            if (busy || closed) return;
            if (providerHiggsfield.IsChecked == true && !HiggsfieldAuth.IsConnected)
            {
                if (!Dialogs.Alert("Você escolheu a conta Higgsfield para as imagens, mas nenhuma conta está conectada.\n\nSalvar assim mesmo?", Title, ask: true))
                    return;
            }
            SetBusy(true);
            try
            {
                var changedKeys = ApplyKeys(settings, keyBoxes, keyBadges);
                UpdateSummaryAndRadioLabels();
                if (providerOpenAi.IsChecked == true && !settings.HasKey("codex"))
                {
                    SetBusy(false);
                    if (!Dialogs.Alert("Você escolheu OpenAI API direta, mas nenhuma chave da OpenAI está configurada.\n\nSalvar assim mesmo?", Title, ask: true))
                        return;
                    SetBusy(true);
                }
                settings.PlanModel = planBox.Text.Trim();
                var imageChoice = imageBox.Text.Trim();
                settings.ImageModel = imageChoice == AutoImageModel ? "" : imageChoice;
                var openAiChoice = openAiImageBox.Text.Trim();
                settings.OpenAiImageModel = openAiChoice == AutoOpenAiModel || openAiChoice.Length == 0 ? "" : openAiChoice;
                var higgsChoice = higgsBox.Text.Trim();
                settings.HiggsfieldModel = higgsChoice == AutoHiggsfieldModel || higgsChoice.Length == 0 ? "" : higgsChoice;
                settings.ImageProvider = providerHiggsfield.IsChecked == true
                    ? "higgsfield"
                    : providerOpenAi.IsChecked == true
                        ? "openai"
                        : "";
                settings.StripManufacturers = strip.IsChecked == true;
                settings.PrivacyAcknowledged = true;
                settings.Save();
                if (changedKeys)
                {
                    AiUi.SetStatus(statusBox, statusText, statusBar, "Aplicando chaves no gateway…", StatusKind.Info, busy: true);
                    try { await GatewayHost.RestartAsync(settings.ProviderKeys(), windowCts.Token); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception error)
                    {
                        if (!closed) MessageBox.Show(window, "As configurações foram salvas, mas o gateway não reiniciou:\n" + error.Message, Title, MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
                if (!closed && window.IsVisible) window.DialogResult = true;
            }
            catch (Exception error)
            {
                if (!closed) AiUi.SetStatus(statusBox, statusText, statusBar, "Não foi possível salvar: " + error.Message, StatusKind.Error);
            }
            finally
            {
                if (!closed) SetBusy(false);
            }
        };

        window.ShowDialog();
    }

    private static string PluginVersion() => typeof(AiSettingsWindow).Assembly.GetName().Version?.ToString() ?? "1.0";

    private static bool ApplyKeys(AiSettings settings, Dictionary<string, PasswordBox> boxes, Dictionary<string, TextBlock> badges)
    {
        var changed = false;
        foreach (var (provider, box) in boxes)
        {
            var typed = box.Password.Trim();
            if (typed.Length == 0) continue;
            if (typed.IndexOfAny(['\r', '\n']) >= 0)
                throw new InvalidOperationException($"A chave de \"{provider}\" contém quebras de linha inválidas.");
            if (typed == "-") settings.Keys.Remove(provider);
            else settings.Keys[provider] = typed;
            box.Clear();
            badges[provider].Text = settings.HasKey(provider) ? "● configurada" : "não configurada";
            badges[provider].Foreground = settings.HasKey(provider) ? AiUi.OkFg : AiUi.MutedFg;
            changed = true;
        }
        return changed;
    }
}
