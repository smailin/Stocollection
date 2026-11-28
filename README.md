# Stocollection

Stocollection é um aplicativo para Windows que organiza sua biblioteca de jogos. O aplicativo está em prévia e usa C#, WPF, .NET 8 e SQLite.

## O que já funciona

- Pesquisar por título e combinar filtros de plataforma, progresso, favoritos, visibilidade e instalação.
- Personalizar o formato e o tamanho das capas, os campos dos cartões e a exibição da lista lateral.
- Selecionar um jogo para ver o painel com capa, capturas, resumo e ações disponíveis. A página completa reúne os detalhes e o editor.
- Marcar favoritos, acompanhar o progresso e adicionar capas e capturas locais.
- Importar jogos da conta Steam, detectar instalações locais e abrir jogos compatíveis. A detecção local funciona sem chave de API.
- Completar metadados pelas fontes configuradas, incluindo Steam, Wikidata e IGDB, com prioridade definida nas configurações.

## Capturas de tela

### Biblioteca

![Biblioteca de jogos em grade com navegação lateral](docs/screenshots/biblioteca.png)

### Detalhes do jogo

![Painel de detalhes com visão geral, capturas e progresso](docs/screenshots/detalhes.png)

### Galeria

![Visualizador de capturas de um jogo](docs/screenshots/galeria.png)

### Configurações

![Configurações de exibição da biblioteca e ordem das fontes](docs/screenshots/configuracoes.png)

## Executar no Windows

Para abrir sem compilar, baixe o ZIP do Windows x64 em [Releases](https://github.com/smailin/Stocollection/releases), extraia a pasta inteira e execute `Stocollection.exe`.

Requer o SDK do .NET 8 com suporte a WPF. O visualizador de mídia online usa o Microsoft Edge WebView2 Runtime.

```powershell
dotnet build GameHub.csproj
dotnet run --project GameHub.csproj
```

O executável gerado é `Stocollection.exe`. O catálogo de demonstração é importado na primeira execução. Os dados do usuário ficam em `%LOCALAPPDATA%\GameHub`, com o catálogo em `gamehub.db`, capas em `covers`, imagens adicionadas em `media` e manuais em `manuals`. Quando salvas pelo usuário, as credenciais das integrações ficam no Gerenciador de Credenciais do Windows.

[Mockup aprovado do protótipo](docs/mockup-aprovado.png)

## Versões

A versão do aplicativo está em `GameHub.csproj`. O projeto usa [versionamento semântico](https://semver.org/lang/pt-BR/) com tags Git no formato `vMAJOR.MINOR.PATCH` e sufixos como `-alpha.1` para prévias. Durante o desenvolvimento inicial, a série `0.x` identifica versões em evolução. A versão do esquema SQLite é controlada pelas migrações do aplicativo.

Para preparar uma versão, atualize `Version` no projeto e registre as mudanças no [histórico](CHANGELOG.md). Compile no Windows, crie uma tag que corresponda à versão e publique as notas em [Releases](https://github.com/smailin/Stocollection/releases). Marque prévias como pré-lançamento.
Este projeto usa ferramentas de inteligencia artificial no processo de desenvolvimento.

## Desenvolvimento

Consulte [AGENTS.md](AGENTS.md) para ver as decisões aprovadas. Para relatar um problema, abra uma [issue](https://github.com/smailin/Stocollection/issues) com a versão do aplicativo, os passos para reproduzir e o resultado esperado.
