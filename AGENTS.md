# GameHub

Use português brasileiro. Desenvolva em etapas e aguarde a validação do diretor do produto antes de iniciar a próxima.

## Estilo de código

Use código conciso, com nomes claros e pouca abstração. Adicione comentários ou faça uma revisão comentada quando o diretor do produto solicitar. Mantenha as respostas sobre implementação curtas e mostre trechos de código quando solicitados.

## Referência e planejamento

A referência visual aprovada está em [docs/mockup-aprovado.png](docs/mockup-aprovado.png). O arquivo AGENTS.md original continha os bytes dessa imagem. O planejamento textual anterior ainda precisa ser incorporado quando estiver disponível.

## Etapa 1 · Biblioteca

- Desenvolva o protótipo para Windows em C# e WPF com .NET 8.
- Use tema escuro, realces azuis e uma barra superior de filtros. O catálogo usa toda a largura disponível.
- O catálogo de demonstração permite buscar por título, filtrar por plataforma ou favoritos e abrir um jogo para ver sua visão geral.
- Os detalhes abrem apenas no painel lateral, junto ao catálogo. Fechar o painel preserva a busca e os filtros. O editor continua ocupando toda a área da janela principal.
- As capas tipográficas e os dados locais são provisórios para validação da interface.
- Preserve o README.md. Registre aqui as próximas decisões conforme forem validadas.

## Etapa 2 · Favoritos

O botão nos detalhes adiciona ou remove o jogo dos favoritos. O filtro da biblioteca reflete a alteração ao voltar, e os favoritos ficam salvos no perfil local do Windows.

## Etapa 3 · Progresso

Nos detalhes, cada jogo pode receber o status Quero jogar, Jogando ou Zerado. O status é salvo automaticamente no perfil local do Windows.

## Etapa 4 · Filtros combináveis

Combine plataforma, progresso, favoritos e busca por título. As opções de um mesmo grupo usam OU, e os grupos ativos usam E entre si. Abra as opções de Plataforma, Progresso e Favoritos em menus expansíveis na barra superior. Mostre a contagem de resultados e permita remover cada filtro ou limpar todos, preservando o texto pesquisado.

## Armazenamento local

O SQLite em %LOCALAPPDATA%/GameHub/gamehub.db é a fonte de dados do catálogo, dos favoritos e do progresso. Na primeira abertura, importe o catálogo de demonstração de [Data/catalog.json](Data/catalog.json) e os favoritos e o progresso legados em uma transação. Preserve os arquivos legados. O JSON é usado para inicializar bancos novos. Mantenha o ID de cada jogo estável ao alterar o título.
## Capas e metadados

O catálogo aceita capa local, descrição, plataforma, data de lançamento, desenvolvedora, publicadora e gêneros. A capa usa um nome de arquivo em %LOCALAPPDATA%/GameHub/covers. Exiba as iniciais quando a imagem estiver indisponível e oculte detalhes ausentes. O par origem e ID externo identifica um registro de integração, enquanto o ID interno mantém favoritos e progresso estáveis. A migração para a versão 2 preserva os dados existentes.

## Edição manual de detalhes

O editor ocupa toda a área da janela principal, com campos em duas colunas. Mantenha Voltar no mesmo ponto fixo no topo dos detalhes e do editor. No editor, Voltar descarta alterações pendentes e Salvar fica ao lado de Voltar, no mesmo grupo de ações. A tela de detalhes permite alterar título, plataforma, data de lançamento, desenvolvedora, publicadora, gêneros, descrição e capa. Preserve o ID interno, a origem, o ID externo, os favoritos e o progresso ao salvar. A versão 3 do banco marca edições manuais com metadata_edited. Futuras integrações devem respeitar esse marcador ao atualizar metadados.

## Importação Steam

A biblioteca importa jogos da conta pelo GetOwnedGames mediante SteamID64 e chave da API fornecida pelo usuário. Com autorização do usuário, salve a chave e o SteamID64 no Gerenciador de Credenciais do Windows após uma consulta bem-sucedida. Permita esquecer ambos no formulário e mantenha os jogos importados. O banco identifica cada registro Steam pelo AppID, preserva favoritos, progresso e metadados manuais, e evita duplicatas em novas importações. O botão Baixar detalhes da Steam consulta os AppIDs já cadastrados e preenche descrição, data, desenvolvedora, publicadora, gêneros e imagem quando disponíveis. Execute o lote em segundo plano e mostre o progresso no rodapé da janela principal. Mantenha busca, navegação e edição disponíveis. Exiba as capas e os detalhes conforme forem salvos, permita interromper o lote e pule os jogos já concluídos na próxima execução. Preserve edições manuais. Armazene as imagens no cache local de capas. Priorize a arte vertical de biblioteca da Steam e exiba a imagem inteira em cartões 2:3. A versão 6 coloca capas antigas da Steam de volta na fila para atualização sem interferir em edições manuais.

## Desempenho da biblioteca

Carregue o SQLite fora da thread da interface na abertura. Mantenha a grade virtualizada: crie e recicle cartões próximos da área visível. A busca e os filtros consideram o catálogo inteiro, inclusive os cartões fora da tela.

## Manuais Steam

Consulte o link oficial de manual ao abrir os detalhes de um jogo Steam. Quando a loja fornecer um PDF, mostre a ação de baixar e abrir. Mantenha a cópia em %LOCALAPPDATA%/GameHub/manuals para reutilização offline. Oculte a ação quando o jogo não tiver PDF oficial disponível.

## Página detalhada da Steam

A versão 7 salva os dados extras da loja no SQLite e os lê ao abrir cada jogo. Mostre capturas, trailers, descrição completa, idiomas, recursos, requisitos, classificação, conquistas, conteúdo relacionado e links quando disponíveis. Exiba o preço como valor da última consulta. Mantenha os arquivos de mídia na origem, com miniaturas na página e links para os originais. O download em segundo plano complementa jogos já consultados e preserva os campos editados manualmente.

## Detalhes da comunidade

Use Wikidata e Wikipédia como fonte independente de metadados. Consulte por AppID quando houver vínculo Steam ou por título exato quando houver um único item confirmado como jogo. Consulte em lotes no mesmo fluxo em segundo plano e permita buscar um jogo individualmente na página de detalhes. Guarde o perfil da comunidade na versão 8 do SQLite, com links de autoria e licença. Preserve os dados da Steam e as edições manuais.

## Menu e fontes de detalhes

Use Biblioteca → Atualizar biblioteca para completar detalhes e mantenha a importação dos jogos da conta em uma ação separada. Nas Opções, concentre as credenciais e a ordem das fontes. Salve a ordem e a troca automática no SQLite, preservando a fonte preferida anterior. Com a troca ativa, consulte apenas jogos sem perfil em qualquer fonte e passe para a próxima quando houver pendências. Respeite Retry-After e guarde a pausa de cada fonte. Com a troca desativada, consulte exclusivamente a primeira fonte. Registre também os jogos sem correspondência confirmada para evitar repetir buscas. A Steam mantém o intervalo de sete dias para novas tentativas quando ainda falta capa.

O IGDB usa credenciais de aplicativo Twitch armazenadas no Gerenciador de Credenciais do Windows, separadas das credenciais Steam. Consulte em lotes com controle de frequência, vincule por AppID quando conhecido e, nos demais casos, aceite somente um título exato e inequívoco. Salve o perfil IGDB separadamente e mostre sua atribuição nos detalhes. A exportação integral do IGDB é reservada a parceiros.

## Gerenciamento dos jogos

No menu Gerenciar, permita ocultar qualquer jogo e restaurá-lo pelo filtro Visibilidade → Só ocultos. Persista a visibilidade no SQLite. A exclusão oferece confirmação e se limita a jogos locais, manuais ou de emulação. Remova apenas o registro do catálogo.

Nas Opções, teste separadamente IGDB, Wikidata e a conexão de detalhes da loja Steam. O teste usa uma consulta mínima, respeita a pausa registrada da fonte e guarda um novo Retry-After quando necessário. O teste do IGDB usa as credenciais salvas, sem exibi-las.

## Tamanho e preenchimento das capas

Distribua as colunas pela largura disponível e mantenha as capas em proporção 2:3. O controle Tamanho das capas altera a quantidade de colunas sem desativar a virtualização. Na atualização, trate capas ausentes ou arquivos perdidos separadamente dos perfis de detalhes. Reaproveite o URL de capa já salvo no IGDB e os vínculos confirmados do catálogo de demonstração antes de consultar fontes. Preserve capas escolhidas ou removidas manualmente.

## Jogos instalados na Steam

Leia a instalação e os manifestos locais da Steam, inclusive em bibliotecas de outras unidades. Confirme a instalação pelo AppID, estado do manifesto e pasta do jogo. Mostre Jogar nos detalhes somente quando o jogo estiver instalado e abra pela Steam usando steam://run/AppID. Em Biblioteca → Detectar jogos instalados da Steam, adicione os jogos locais ausentes pelo AppID sem exigir chave e preserve os dados de jogos já cadastrados.

## Campos fixos dos jogos

A versão 12 separa identificação, lançamento, características, descrição e notas, mídia e links, biblioteca pessoal e execução. Os perfis das fontes continuam salvos separadamente e preenchem os campos confirmados pela ordem configurada. Preserve alterações manuais por campo, inclusive quando um valor é removido. As edições legadas mantêm a proteção dos campos que o editor antigo permitia alterar.

Mantenha a data de lançamento na plataforma separada do primeiro lançamento. A ordenação por lançamento usa a data da plataforma e separa jogos lançados de registros sem data confirmada, jogos em acesso antecipado, conteúdo futuro e tipos como demo, beta e playtest. IDs internos, vínculos de integração e dados de instalação são de consulta. A Steam continua gerenciando a instalação e execução de seus jogos.

## Lista lateral da biblioteca

A busca e o botão de filtros ficam acima da lista lateral. A lista acompanha os filtros e a ordenação da grade, ajusta a largura à janela e sincroniza a seleção com os cartões. O mesmo menu de contexto funciona nos jogos das duas visualizações, inclusive nos resultados da busca.

## Versionamento e executável

Atualize a versão em GameHub.csproj e registre no CHANGELOG.md a cada mudança no aplicativo. Durante uma mesma prévia, avance o número após alpha. Para versões estáveis, use PATCH para correções, MINOR para recursos compatíveis e MAJOR para mudanças incompatíveis. Alterações apenas de documentação mantêm a versão do aplicativo.

Ao substituir ou gerar um executável diferente, informe na entrega que ele mudou, qual é a nova versão e o caminho do arquivo.

## Verificação

Compile com `dotnet build GameHub.csproj` e execute com `dotnet run --project GameHub.csproj`. Se o comando estiver fora do PATH, use o executável em `C:\Program Files\dotnet\dotnet.exe`.
