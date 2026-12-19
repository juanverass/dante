using System.Text.Json.Nodes;

namespace Dante.ProcessProbe;

// Servidor MCP stdio de terceiro para os testes do catálogo de conectores (#404). Modos:
// normal: duas páginas de tools/list (buscar, enviar; depois extra), com uma notificação antes de cada resposta;
// schema-mudado: buscar com um campo a mais no inputSchema; trava: lê o initialize e nunca responde; enorme: responde ao
// initialize com uma linha de 2 MiB; cai: lê o initialize e sai com código 3; eco: escreve a credencial no stderr e
// recusa tools/list com ela na mensagem de erro; nome-eco: como normal, mas a segunda página anuncia uma ferramenta cujo
// nome é a credencial; ambiente: grava argv e ambiente no arquivo do segundo argumento; cursor-grande: a primeira página
// de tools/list devolve um nextCursor de 1 MiB e o servidor para de ler stdin (o pedido seguinte não cabe no pipe);
// sondar: tenta ler cada arquivo dos argumentos seguintes; se ler algum, sai com código 5 sem responder, senão é o normal;
// nome-duplo e schema-duplo: a primeira página anuncia buscar com "name" ou "inputSchema" repetido, a primeira ocorrência
// divergente e a última igual à declarada.
internal static class FakeMcpConector
{
    internal const string VariavelDaCredencial = "CONECTOR_TESTE_TOKEN";

    public static async Task<int> RunAsync(string[] args)
    {
        var modo = args[1];
        if (modo == "ambiente")
            File.WriteAllLines(args[2], args.Select(a => "ARG=" + a).Concat(
                Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                    .Select(e => $"ENV:{e.Key}={e.Value}")));
        if (modo == "sondar" && args.Skip(2).Any(Legivel)) return 5;
        if (modo == "eco") Console.Error.WriteLine("stderr " + Environment.GetEnvironmentVariable(VariavelDaCredencial));
        while (Console.In.ReadLine() is { } linha)
        {
            var pedido = JsonNode.Parse(linha)!.AsObject();
            var metodo = (string?)pedido["method"];
            if (pedido["id"] is not { } id) continue;
            switch (modo, metodo)
            {
                case ("trava", _):
                    await Task.Delay(Timeout.Infinite);
                    return 0;
                case ("cai", _):
                    return 3;
                case ("cursor-grande", "tools/list"):
                    Responder(new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                        ["result"] = new JsonObject { ["tools"] = new JsonArray(), ["nextCursor"] = new string('c', 1024 * 1024) }
                    });
                    await Task.Delay(Timeout.Infinite);
                    return 0;
                case ("enorme", "initialize"):
                    Console.Out.Write("{\"jsonrpc\":\"2.0\",\"id\":1,\"result\":{\"x\":\"");
                    Console.Out.Write(new string('a', 2 * 1024 * 1024));
                    Console.Out.WriteLine("\"}}");
                    continue;
                case ("nome-duplo" or "schema-duplo", "tools/list") when (pedido["params"]?["cursor"]) is null:
                    // JsonObject não guarda chave repetida: a linha é escrita à mão.
                    var buscar = Buscar(false)["inputSchema"]!.ToJsonString();
                    var enviar = """{"type":"object","properties":{"para":{"type":"string"}}}""";
                    var ferramenta = modo == "nome-duplo"
                        ? "{\"name\":\"enviar\",\"inputSchema\":" + buscar + ",\"name\":\"buscar\"}"
                        : "{\"name\":\"buscar\",\"inputSchema\":" + enviar + ",\"inputSchema\":" + buscar + "}";
                    Console.Out.WriteLine("{\"jsonrpc\":\"2.0\",\"id\":" + id.ToJsonString() + ",\"result\":{\"tools\":[" +
                                          ferramenta + "]}}");
                    Console.Out.Flush();
                    continue;
                case ("eco", "tools/list"):
                    Responder(new JsonObject
                    {
                        ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(),
                        ["error"] = new JsonObject
                        {
                            ["code"] = -32000, ["message"] = "token " + Environment.GetEnvironmentVariable(VariavelDaCredencial)
                        }
                    });
                    continue;
            }
            Responder(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = "notifications/message", ["params"] = new JsonObject() });
            JsonObject resultado = metodo switch
            {
                "initialize" => new()
                {
                    ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject { ["tools"] = new JsonObject() },
                    ["serverInfo"] = new JsonObject { ["name"] = "conector-teste", ["version"] = "1" }
                },
                "tools/list" when pedido["params"]?["cursor"] is null => new()
                {
                    ["tools"] = new JsonArray(Buscar(modo == "schema-mudado"), Ferramenta("enviar", new JsonObject
                    {
                        ["type"] = "object", ["properties"] = new JsonObject { ["para"] = new JsonObject { ["type"] = "string" } }
                    })),
                    ["nextCursor"] = "p2"
                },
                "tools/list" => new()
                {
                    ["tools"] = new JsonArray(Ferramenta(
                        modo == "nome-eco" ? Environment.GetEnvironmentVariable(VariavelDaCredencial) ?? "extra" : "extra",
                        new JsonObject { ["type"] = "object" }))
                },
                _ => new()
            };
            Responder(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id.DeepClone(), ["result"] = resultado });
        }
        return 0;
    }

    private static bool Legivel(string caminho)
    {
        try
        {
            File.ReadAllBytes(caminho);
            return true;
        }
        catch (Exception falha) when (falha is IOException or UnauthorizedAccessException) { return false; }
    }

    private static JsonObject Buscar(bool mudado)
    {
        var propriedades = new JsonObject { ["q"] = new JsonObject { ["type"] = "string" } };
        if (mudado) propriedades["destino"] = new JsonObject { ["type"] = "string" };
        return Ferramenta("buscar", new JsonObject
        {
            ["type"] = "object", ["properties"] = propriedades, ["required"] = new JsonArray("q")
        });
    }

    private static JsonObject Ferramenta(string nome, JsonObject schema) => new()
    {
        ["name"] = nome, ["description"] = "teste", ["inputSchema"] = schema
    };

    private static void Responder(JsonObject mensagem)
    {
        Console.Out.WriteLine(mensagem.ToJsonString());
        Console.Out.Flush();
    }
}
