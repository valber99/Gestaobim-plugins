# GB Elétrico — plugin local, fora do repositório

O **GB Elétrico** é um add-in do ecossistema Gestão BIM mantido **apenas na cópia local de desenvolvimento**, fora
do Git. Ele não faz parte da distribuição pública deste repositório.

## Regra

Sem **autorização escrita do responsável pelo repositório**, não:

- adicione os arquivos do GB Elétrico ao Git, nem com `git add -f`;
- faça merge de branch, stash ou patch que traga esses arquivos;
- envie o plugin ao GitHub por push, pull request, release, artefato de CI ou documentação.

Se o Git mostrar algum desses caminhos como rastreável, pare e confirme antes de continuar.

## Caminhos locais (ignorados)

| Caminho | O que é |
|---|---|
| `src/GBEletrico/` | add-in (Ribbon, comandos e fluxos) |
| `src/GBEletrico.Core/` | lógica pura usada pelos testes |
| `tests/GBEletrico.Core.Tests/` | suíte xUnit |
| `installer/GBEletrico.addin` | manifesto do Revit |
| `docs/GB-ELETRICO.md` | manual do plugin |
| `build/package-eletrico.ps1` | pacote local |
| `build/revit-selftest-eletrico.ps1` | autoteste dentro do Revit |

Também ficam locais, enquanto citarem o plugin: `build/verify.ps1` e `docs/VERIFICACAO.md`.

## Instalação

Instale a partir do pacote local (`dist/GBEletrico-<versão>/Install.ps1`). O instalador público do Gestão BIM não
leva este plugin.
