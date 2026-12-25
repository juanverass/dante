using Dante.Application.Esteira;
using Dante.Application.Execucoes;

namespace Dante.Tests;

// #423 (AD-134): o próximo passo da atualização de uma PR atrasada é função só dos fatos lidos agora. Sem banco nem Git.
public sealed class DecisaoDaAtualizacaoDaPrTests
{
    private const string HashA = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string HashB = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";

    [Fact]
    public void AtrasadaOuEmConflitoIntegraEEmDiaNaoFazNada()
    {
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, Tipo(Fatos(SituacaoFrenteAPrincipal.Atrasada)));
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, Tipo(Fatos(SituacaoFrenteAPrincipal.EmConflito)));
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, Tipo(Fatos(SituacaoFrenteAPrincipal.EmDia)));
        // Sem leitura, nada é feito com base num palpite.
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, Tipo(Fatos(SituacaoFrenteAPrincipal.Desconhecida)));
    }

    [Fact]
    public void SoPrDoDanteSemCommitAlheioEAtualizada()
    {
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, Tipo(Fatos(SituacaoFrenteAPrincipal.Atrasada) with { PrDoDante = false }));
        var alheio = Decidir(Fatos(SituacaoFrenteAPrincipal.Atrasada) with { CommitAlheio = true });
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, alheio.Tipo);
        Assert.Contains("não publicou", alheio.Motivo);
        // Mesmo no meio de uma atualização, um commit de outra pessoa para tudo.
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(Fatos(SituacaoFrenteAPrincipal.Atrasada) with
        {
            CommitAlheio = true, Etapa = EtapaDaAtualizacao.Integrada, HashAtual = HashA, HashValidado = HashA,
            Validacao = SituacaoDaValidacao.Aprovada
        }));
    }

    [Fact]
    public void DepoisDoLimiteChamaODono()
    {
        var ultima = Fatos(SituacaoFrenteAPrincipal.Atrasada) with
        {
            AtualizacoesPublicadas = DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes - 1
        };
        Assert.Equal(TipoDePassoDaAtualizacao.Integrar, Tipo(ultima));
        var esgotada = Decidir(ultima with { AtualizacoesPublicadas = DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes });
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, esgotada.Tipo);
        Assert.Contains("limite", esgotada.Motivo);
        // Em dia, o limite não importa: nada a fazer.
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, Tipo(ultima with
        {
            Situacao = SituacaoFrenteAPrincipal.EmDia, AtualizacoesPublicadas = DecisaoDaAtualizacaoDaPr.MaximoDeAtualizacoes
        }));
    }

    [Fact]
    public void SemConflitoValidaEPublicaSemNovaRevisao()
    {
        var integrada = Fatos(SituacaoFrenteAPrincipal.EmDia) with { Etapa = EtapaDaAtualizacao.Integrada, HashAtual = HashA };
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(integrada));
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(integrada with
        {
            Validacao = SituacaoDaValidacao.Aprovada, HashValidado = HashB
        }));
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(integrada with
        {
            Validacao = SituacaoDaValidacao.Indisponivel, HashValidado = HashA
        }));
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(integrada with
        {
            Validacao = SituacaoDaValidacao.Reprovada, HashValidado = HashA
        }));
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(integrada with
        {
            Validacao = SituacaoDaValidacao.NaoConfigurada, HashValidado = HashA
        }));
        Assert.Equal(TipoDePassoDaAtualizacao.Publicar, Tipo(integrada with
        {
            Validacao = SituacaoDaValidacao.Aprovada, HashValidado = HashA
        }));
    }

    [Fact]
    public void ConflitoTemUmaRodadaDoImplementadorEExigeValidacaoENovaRevisaoNoMesmoHash()
    {
        var conflito = Fatos(SituacaoFrenteAPrincipal.EmConflito) with { Etapa = EtapaDaAtualizacao.EmConflito };
        Assert.Equal(TipoDePassoDaAtualizacao.CorrigirConflito, Tipo(conflito));

        var resolvida = conflito with { RodadaDoImplementadorFeita = true, HashAtual = HashA };
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(resolvida));
        var validada = resolvida with { Validacao = SituacaoDaValidacao.Aprovada, HashValidado = HashA };
        // A resolução mudou o artefato: o revisor olha de novo, mesmo que a validação tenha passado.
        Assert.Equal(TipoDePassoDaAtualizacao.Revisar, Tipo(validada));
        Assert.Equal(TipoDePassoDaAtualizacao.Revisar, Tipo(validada with { HashRevisado = HashB, RevisaoAprovada = true }));
        Assert.Equal(TipoDePassoDaAtualizacao.Concluir, Tipo(validada with { HashRevisado = HashA, RevisaoAprovada = true }));

        // Mudou depois da revisão e da validação: as duas de novo, nunca a conclusão.
        var mudou = validada with { HashRevisado = HashA, RevisaoAprovada = true, HashAtual = HashB };
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(mudou));
        Assert.Equal(TipoDePassoDaAtualizacao.Revisar, Tipo(mudou with { HashValidado = HashB }));

        // Uma rodada só: revisão recusada ou validação reprovada chamam o dono.
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(validada with { HashRevisado = HashA, RevisaoAprovada = false }));
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(resolvida with
        {
            Validacao = SituacaoDaValidacao.Reprovada, HashValidado = HashA
        }));
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(conflito with { RodadaDoImplementadorFeita = true }));

        // O merge resolvido gravado sai só no artefato exato revisado e validado.
        var concluida = validada with { Etapa = EtapaDaAtualizacao.Concluida, HashRevisado = HashA, RevisaoAprovada = true };
        Assert.Equal(TipoDePassoDaAtualizacao.Publicar, Tipo(concluida));
    }

    // Publicar exige o hash do artefato a publicar, lido agora, igual ao validado (e, no conflito, ao revisado): hash ausente ou
    // diferente depois da conclusão nunca publica.
    [Theory]
    [InlineData("sem_hashes")]
    [InlineData("atual_ausente")]
    [InlineData("atual_divergente")]
    [InlineData("revisado_ausente")]
    [InlineData("revisao_recusada")]
    [InlineData("validado_ausente")]
    [InlineData("validacao_reprovada")]
    public void ConcluidaSoPublicaOArtefatoRevisadoEValidado(string caso)
    {
        var concluida = Fatos(SituacaoFrenteAPrincipal.EmDia) with
        {
            Etapa = EtapaDaAtualizacao.Concluida, RodadaDoImplementadorFeita = true, HashAtual = HashA, HashRevisado = HashA,
            RevisaoAprovada = true, HashValidado = HashA, Validacao = SituacaoDaValidacao.Aprovada
        };
        Assert.Equal(TipoDePassoDaAtualizacao.Publicar, Tipo(concluida));
        var alterada = caso switch
        {
            "sem_hashes" => concluida with { HashAtual = null, HashRevisado = null, HashValidado = null, Validacao = null, RevisaoAprovada = null },
            "atual_ausente" => concluida with { HashAtual = null },
            "atual_divergente" => concluida with { HashAtual = HashB },
            "revisado_ausente" => concluida with { HashRevisado = null, RevisaoAprovada = null },
            "revisao_recusada" => concluida with { RevisaoAprovada = false },
            "validado_ausente" => concluida with { HashValidado = null, Validacao = null },
            _ => concluida with { Validacao = SituacaoDaValidacao.Reprovada }
        };
        var passo = Decidir(alterada);
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, passo.Tipo);
        Assert.Contains("nada é publicado", passo.Motivo);
    }

    // Na integração sem conflito, Aprovada com os dois hashes nulos não vale: sem o hash do commit gravado, nada sai.
    [Fact]
    public void IntegradaSemHashNaoPublica()
    {
        var semHashes = Fatos(SituacaoFrenteAPrincipal.EmDia) with
        {
            Etapa = EtapaDaAtualizacao.Integrada, Validacao = SituacaoDaValidacao.Aprovada
        };
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(semHashes));
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(semHashes with { HashAtual = HashA }));
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(semHashes with { HashAtual = HashA, HashValidado = HashB }));
        Assert.Equal(TipoDePassoDaAtualizacao.Publicar, Tipo(semHashes with { HashAtual = HashA, HashValidado = HashA }));
    }

    // A publicação pelo gateway, uma vez: pedida, aprovada e executada; em execução ou incerta, espera ou chama o dono; publicada,
    // nada mais.
    [Fact]
    public void PublicacaoSegueOGatewaySemRepetir()
    {
        var pronta = Fatos(SituacaoFrenteAPrincipal.EmDia) with
        {
            Etapa = EtapaDaAtualizacao.Integrada, HashAtual = HashA, HashValidado = HashA, Validacao = SituacaoDaValidacao.Aprovada
        };
        var id = Guid.NewGuid();
        SituacaoDaAcao Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao estado, int semEfeito = 0,
            ConferenciaDoEfeito? conferencia = null) => new(id, estado, null, semEfeito) { Conferencia = conferencia };
        Assert.Equal((TipoDePassoDaAtualizacao.Publicar, (Guid?)null), Passo(pronta));
        Assert.Equal((TipoDePassoDaAtualizacao.Publicar, (Guid?)id),
            Passo(pronta with { Publicacao = Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao.Pendente) }));
        Assert.Equal(TipoDePassoDaAtualizacao.Aguardar,
            Tipo(pronta with { Publicacao = Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao.EmExecucao) }));
        Assert.Equal(TipoDePassoDaAtualizacao.Nada,
            Tipo(pronta with { Publicacao = Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao.Executada) }));
        Assert.Equal(TipoDePassoDaAtualizacao.Aguardar, Tipo(pronta with
        {
            Publicacao = Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao.Incerto, conferencia: ConferenciaDoEfeito.Pendente)
        }));
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(pronta with
        {
            Publicacao = Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao.Incerto, conferencia: ConferenciaDoEfeito.NaoConfirmado)
        }));
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa,
            Tipo(pronta with { Publicacao = Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao.Recusada) }));
        Assert.Equal((TipoDePassoDaAtualizacao.Publicar, (Guid?)null),
            Passo(pronta with { Publicacao = Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao.Falhou, 1) }));
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(pronta with
        {
            Publicacao = Acao(Dante.Domain.Execucoes.EstadoDaAprovacaoDeAcao.Falhou, DecisaoDaEsteira.MaximoSemEfeito)
        }));
    }

    // O dono chamado não é chamado de novo na mesma situação, e PR fechada não é tocada.
    [Fact]
    public void AguardandoODonoOuPrFechadaNaoAge()
    {
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, Tipo(Fatos(SituacaoFrenteAPrincipal.Atrasada) with { AguardandoDono = "limite" }));
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, Tipo(Fatos(SituacaoFrenteAPrincipal.Atrasada) with
        {
            AguardandoDono = "limite", CommitAlheio = true
        }));
        Assert.Equal(TipoDePassoDaAtualizacao.Nada, Tipo(Fatos(SituacaoFrenteAPrincipal.Atrasada) with { PrAberta = false }));
    }

    [Fact]
    public void ConflitoEmMigrationRecusaOuIncertaParamEExplicam()
    {
        var migration = Decidir(Fatos(SituacaoFrenteAPrincipal.EmConflito) with
        {
            Etapa = EtapaDaAtualizacao.ConflitoEmMigration, Migrations = ["src/Infra/Migrations/20261219_Nova.cs"]
        });
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, migration.Tipo);
        Assert.Contains("src/Infra/Migrations/20261219_Nova.cs", migration.Motivo);
        Assert.Contains("não resolve nem gera migration", migration.Motivo);

        var recusada = Decidir(Fatos(SituacaoFrenteAPrincipal.Atrasada) with
        {
            Etapa = EtapaDaAtualizacao.Recusada, Motivo = "worktree suja"
        });
        Assert.Equal((TipoDePassoDaAtualizacao.ChamarPessoa, true), (recusada.Tipo, recusada.Motivo.Contains("worktree suja")));
        var incerta = Decidir(Fatos(SituacaoFrenteAPrincipal.Atrasada) with { Etapa = EtapaDaAtualizacao.Incerta });
        Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, incerta.Tipo);
        Assert.Contains("nada é repetido", incerta.Motivo);
    }

    // Nunca há passo de merge na principal nem de rebase: o conjunto de passos é fechado.
    [Fact]
    public void NenhumPassoFazMergeNaPrincipal() =>
        Assert.DoesNotContain(Enum.GetNames<TipoDePassoDaAtualizacao>(),
            nome => nome.Contains("Merge", StringComparison.OrdinalIgnoreCase) ||
                    nome.Contains("Rebase", StringComparison.OrdinalIgnoreCase));

    [Theory]
    [InlineData("src/Dante.Infrastructure/Persistencia/Migrations/20261219_Nova.cs", true)]
    [InlineData("db/migrations/001_inicial.sql", true)]
    [InlineData("Migration/x.sql", true)]
    [InlineData("src/Dante.Infrastructure/Persistencia/DanteDbContextModelSnapshot.cs", true)]
    [InlineData("docs/migrations.md", false)]
    [InlineData("src/Migrador.cs", false)]
    [InlineData("README.md", false)]
    public void ReconheceArquivoDeMigration(string caminho, bool eh) => Assert.Equal(eh, ArquivosDeMigration.Eh(caminho));

    private static FatosDaAtualizacaoDaPr Fatos(SituacaoFrenteAPrincipal situacao) =>
        new() { PrDoDante = true, Situacao = situacao, AtualizacoesPublicadas = 0 };

    private static TipoDePassoDaAtualizacao Tipo(FatosDaAtualizacaoDaPr fatos) => Decidir(fatos).Tipo;

    // O artefato é o par hash e árvore. Nos casos que só variam o hash, a árvore acompanha o hash (a mesma árvore para o mesmo
    // hash); os casos de árvore divergente com o mesmo hash a informam explicitamente.
    private static PassoDaAtualizacao Decidir(FatosDaAtualizacaoDaPr fatos) => DecisaoDaAtualizacaoDaPr.Decidir(fatos with
    {
        ArvoreAtual = fatos.ArvoreAtual ?? ArvoreDo(fatos.HashAtual),
        ArvoreValidada = fatos.ArvoreValidada ?? ArvoreDo(fatos.HashValidado),
        ArvoreRevisada = fatos.ArvoreRevisada ?? ArvoreDo(fatos.HashRevisado)
    });

    private static string? ArvoreDo(string? hash) => hash is null ? null : new string(hash[0] == 'a' ? '1' : '2', 40);

    // Migrations em conflito que enchem o evento: qualquer que seja o espaço que a primeira lista deixa, a segunda (ou a
    // propriedade vazia dela) nunca passa do limite; a lista que não cabe com ao menos um caminho fica de fora, e o total diz
    // quantos há. O evento é lido de volta.
    [Fact]
    public void ListasDeCaminhosNuncaPassamDoLimiteDoEventoQualquerQueSejaOEspacoQueSobra()
    {
        var execucao = new Dante.Domain.Execucoes.Execucao(7, Dante.Domain.Execucoes.TipoDeExecucao.Tarefa, "cli-local", 990, "{}", "x",
            AutorizacaoPreviaDominioTests.Quando, Guid.NewGuid());
        var sobras = new HashSet<int>();
        for (var tamanho = 30; tamanho < 90; tamanho++)
        {
            var migrations = Enumerable.Range(0, 200).Select(i => $"src/Migrations/{i:000}_{new string('m', tamanho)}.cs").ToArray();
            var passo = new PassoRegistradoDaAtualizacao(FaseDaAtualizacao.ConflitoEmMigration, 500)
            {
                Head = new string('a', 40), Principal = new string('b', 40), Conflitos = migrations, Migrations = migrations
            };
            var dados = RegistroDaAtualizacaoDaPr.Dados(passo);
            Assert.True(dados.Length <= Dante.Domain.Execucoes.EventoDeOrquestracao.TamanhoMaximoDosDados, $"{tamanho}: {dados.Length}");
            var evento = RegistroDaAtualizacaoDaPr.Evento(execucao, passo, AutorizacaoPreviaDominioTests.Quando);
            var lido = Assert.Single(RegistroDaAtualizacaoDaPr.Ler([evento], 500));
            Assert.Equal((200, 200), (lido.TotalDeMigrations, lido.TotalDeConflitos));
            Assert.Equal(migrations.Take(lido.Migrations.Count), lido.Migrations);
            Assert.NotEmpty(lido.Migrations);
            sobras.Add(Dante.Domain.Execucoes.EventoDeOrquestracao.TamanhoMaximoDosDados - dados.Length);
            if (!dados.Contains("\"conflitos\":")) Assert.Empty(lido.Conflitos);
        }
        // Os casos cobrem a sobra menor que o custo da propriedade vazia (,"conflitos":[] tem 15 caracteres).
        Assert.Contains(sobras, sobra => sobra < 15);
    }

    // O mesmo hash canônico com outra árvore Git (o bit executável de um arquivo novo): não é o artefato validado nem o revisado.
    [Fact]
    public void MesmoHashComOutraArvoreNaoValeComoValidadoNemRevisado()
    {
        var outra = new string('9', 40);
        var conflito = Fatos(SituacaoFrenteAPrincipal.EmDia) with
        {
            Etapa = EtapaDaAtualizacao.EmConflito, RodadaDoImplementadorFeita = true, HashAtual = HashA,
            HashValidado = HashA, Validacao = SituacaoDaValidacao.Aprovada, HashRevisado = HashA, RevisaoAprovada = true
        };
        Assert.Equal(TipoDePassoDaAtualizacao.Concluir, Tipo(conflito));
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(conflito with { ArvoreAtual = outra }));
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(conflito with { ArvoreValidada = outra }));
        Assert.Equal(TipoDePassoDaAtualizacao.Revisar, Tipo(conflito with { ArvoreRevisada = outra }));

        var concluida = conflito with { Etapa = EtapaDaAtualizacao.Concluida };
        Assert.Equal(TipoDePassoDaAtualizacao.Publicar, Tipo(concluida));
        foreach (var alterada in new[]
                 {
                     concluida with { ArvoreAtual = outra }, concluida with { ArvoreValidada = outra },
                     concluida with { ArvoreRevisada = outra }
                 })
            Assert.Equal(TipoDePassoDaAtualizacao.ChamarPessoa, Tipo(alterada));

        var integrada = Fatos(SituacaoFrenteAPrincipal.EmDia) with
        {
            Etapa = EtapaDaAtualizacao.Integrada, HashAtual = HashA, HashValidado = HashA, Validacao = SituacaoDaValidacao.Aprovada
        };
        Assert.Equal(TipoDePassoDaAtualizacao.Publicar, Tipo(integrada));
        Assert.Equal(TipoDePassoDaAtualizacao.Validar, Tipo(integrada with { ArvoreValidada = outra }));
    }

    private static (TipoDePassoDaAtualizacao, Guid?) Passo(FatosDaAtualizacaoDaPr fatos) =>
        Decidir(fatos) is var passo ? (passo.Tipo, passo.Aprovacao) : default;
}
