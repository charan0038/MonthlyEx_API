using System.ComponentModel;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using ModelContextProtocol.Server;
using MonthExpenses.Api.Mcp;

namespace MonthExpenses.Api.Controllers;

public sealed class VoiceCommandRequest
{
    public string Command { get; set; } = string.Empty;
    public string? CurrentMonthYear { get; set; }
}

[ApiController]
[Authorize]
[Route("api/ai")]
[EnableRateLimiting("api-policy")]
public sealed class AiAssistantController(
    ExpenseMcpTools mcpTools,
    IHttpClientFactory httpClientFactory,
    IConfiguration configuration,
    ILogger<AiAssistantController> logger) : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private static readonly HashSet<string> MutatingTools = new(StringComparer.OrdinalIgnoreCase)
    {
        nameof(ExpenseMcpTools.AddTransaction),
        nameof(ExpenseMcpTools.UpdateTransaction),
        nameof(ExpenseMcpTools.DeleteTransaction),
        nameof(ExpenseMcpTools.SetBudget),
        nameof(ExpenseMcpTools.CashCheckout),
        nameof(ExpenseMcpTools.RolloverBalance),
        nameof(ExpenseMcpTools.CreateCategory)
    };

    private static readonly MethodInfo[] McpToolMethods = typeof(ExpenseMcpTools)
        .GetMethods(BindingFlags.Public | BindingFlags.Instance)
        .Where(m => m.GetCustomAttribute<McpServerToolAttribute>() != null)
        .ToArray();

    [HttpPost("voice")]
    public async Task<IActionResult> ProcessVoiceCommand([FromBody] VoiceCommandRequest request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.Command))
        {
            return BadRequest(new { message = "Voice command text cannot be empty." });
        }

        var activeMonth = string.IsNullOrWhiteSpace(request.CurrentMonthYear)
            ? DateTime.UtcNow.ToString("yyyy-MM")
            : request.CurrentMonthYear.Trim();

        var apiKey = ResolveGeminiApiKey();
        if (string.IsNullOrWhiteSpace(apiKey) || !apiKey.StartsWith("AIza", StringComparison.Ordinal))
        {
            try
            {
                var keyless = await KeylessVoiceCommandRouter.ExecuteAsync(mcpTools, request.Command, activeMonth);
                return Ok(new
                {
                    reply = keyless.Reply,
                    actionsExecuted = keyless.ActionsExecuted,
                    dataChanged = keyless.DataChanged,
                    categoriesChanged = keyless.CategoriesChanged,
                    mode = "keyless-mcp"
                });
            }
            catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or KeyNotFoundException)
            {
                return BadRequest(new { message = ex.Message });
            }
        }

        var model = configuration["Gemini:Model"];
        if (string.IsNullOrWhiteSpace(model))
        {
            model = "gemini-2.5-flash";
        }

        var todayUtc = DateTime.UtcNow.ToString("yyyy-MM-dd");

        var systemPrompt =
            $"You are Vessel Voice Assistant for an expense tracker app. Today's date (UTC) is {todayUtc}. " +
            $"The user is currently viewing month {activeMonth}. " +
            "Always use the provided MCP tools to read or modify the user's finances—never fabricate numbers. " +
            "Respond briefly (1-2 clear sentences suitable for voice playback), using INR (₹) for currency, and match the user's language/tone (English or Tanglish).";

        var contents = new JsonArray
        {
            new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray
                {
                    new JsonObject { ["text"] = request.Command.Trim() }
                }
            }
        };

        var declarations = BuildGeminiFunctionDeclarations();
        var executedTools = new List<string>();
        var dataChanged = false;
        var categoriesChanged = false;
        var client = httpClientFactory.CreateClient();
        var endpoint = $"https://generativelanguage.googleapis.com/v1beta/models/{model}:generateContent";

        for (var round = 0; round < 6; round++)
        {
            var payload = new JsonObject
            {
                ["systemInstruction"] = new JsonObject
                {
                    ["parts"] = new JsonArray { new JsonObject { ["text"] = systemPrompt } }
                },
                ["contents"] = contents,
                ["tools"] = new JsonArray
                {
                    new JsonObject { ["functionDeclarations"] = declarations }
                }
            };

            using var httpReq = new HttpRequestMessage(HttpMethod.Post, endpoint)
            {
                Content = new StringContent(payload.ToJsonString(), Encoding.UTF8, "application/json")
            };
            httpReq.Headers.Add("x-goog-api-key", apiKey);

            using var httpResp = await client.SendAsync(httpReq, ct);
            var rawJson = await httpResp.Content.ReadAsStringAsync(ct);

            if (!httpResp.IsSuccessStatusCode)
            {
                logger.LogWarning("Gemini API returned {Status}: {Body}", (int)httpResp.StatusCode, rawJson);
                var status = (int)httpResp.StatusCode;
                var errMsg = ExtractGeminiErrorMessage(rawJson) ?? "Failed to reach Gemini API.";
                var isApiKeyError = status is 401 or 403 ||
                                    rawJson.Contains("API_KEY_INVALID", StringComparison.OrdinalIgnoreCase) ||
                                    errMsg.Contains("API key", StringComparison.OrdinalIgnoreCase);

                return StatusCode(status is 400 or 401 or 403 ? 400 : 502, new
                {
                    requiresApiKey = isApiKeyError,
                    message = errMsg
                });
            }

            using var doc = JsonDocument.Parse(rawJson);
            var candidateContent = doc.RootElement
                .GetProperty("candidates")[0]
                .GetProperty("content");

            contents.Add(JsonNode.Parse(candidateContent.GetRawText())!);

            var functionCalls = candidateContent.GetProperty("parts")
                .EnumerateArray()
                .Where(p => p.TryGetProperty("functionCall", out _))
                .Select(p => p.GetProperty("functionCall"))
                .ToList();

            if (functionCalls.Count == 0)
            {
                var replyText = string.Join(" ", candidateContent.GetProperty("parts")
                    .EnumerateArray()
                    .Where(p => p.TryGetProperty("text", out _))
                    .Select(p => p.GetProperty("text").GetString())
                    .Where(s => !string.IsNullOrWhiteSpace(s)));

                return Ok(new
                {
                    reply = string.IsNullOrWhiteSpace(replyText) ? "Done." : replyText,
                    actionsExecuted = executedTools,
                    dataChanged,
                    categoriesChanged
                });
            }

            var responseParts = new JsonArray();
            foreach (var call in functionCalls)
            {
                var toolName = call.GetProperty("name").GetString() ?? string.Empty;
                var args = call.TryGetProperty("args", out var argsEl) ? argsEl : default;
                var toolOutput = await InvokeMcpToolAsync(toolName, args);

                executedTools.Add(toolName);
                if (MutatingTools.Contains(toolName))
                {
                    dataChanged = true;
                }
                if (string.Equals(toolName, nameof(ExpenseMcpTools.CreateCategory), StringComparison.OrdinalIgnoreCase))
                {
                    categoriesChanged = true;
                }

                responseParts.Add(new JsonObject
                {
                    ["functionResponse"] = new JsonObject
                    {
                        ["name"] = toolName,
                        ["response"] = toolOutput
                    }
                });
            }

            contents.Add(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = responseParts
            });
        }

        return Ok(new
        {
            reply = "Completed requested actions.",
            actionsExecuted = executedTools,
            dataChanged,
            categoriesChanged
        });
    }

    private string? ResolveGeminiApiKey()
    {
        var headerKey = Request.Headers["X-Gemini-Api-Key"].FirstOrDefault()?.Trim();
        if (!string.IsNullOrWhiteSpace(headerKey))
        {
            return headerKey;
        }

        var configKey = configuration["Gemini:ApiKey"]?.Trim();
        if (!string.IsNullOrWhiteSpace(configKey))
        {
            return configKey;
        }

        return Environment.GetEnvironmentVariable("GEMINI_API_KEY")?.Trim();
    }

    private async Task<JsonNode> InvokeMcpToolAsync(string toolName, JsonElement args)
    {
        var method = McpToolMethods.FirstOrDefault(m =>
            string.Equals(m.Name, toolName, StringComparison.OrdinalIgnoreCase));

        if (method == null)
        {
            return new JsonObject { ["error"] = $"Unknown MCP tool '{toolName}'." };
        }

        try
        {
            var parameters = method.GetParameters();
            var boundArgs = new object?[parameters.Length];

            for (var i = 0; i < parameters.Length; i++)
            {
                var p = parameters[i];
                if (args.ValueKind == JsonValueKind.Object &&
                    TryGetPropertyCaseInsensitive(args, p.Name!, out var propVal) &&
                    propVal.ValueKind != JsonValueKind.Null)
                {
                    var targetType = Nullable.GetUnderlyingType(p.ParameterType) ?? p.ParameterType;
                    boundArgs[i] = JsonSerializer.Deserialize(propVal.GetRawText(), targetType, JsonOptions);
                }
                else
                {
                    boundArgs[i] = p.HasDefaultValue ? p.DefaultValue : null;
                }
            }

            var rawResult = method.Invoke(mcpTools, boundArgs);
            object? finalResult = rawResult;

            if (rawResult is Task task)
            {
                await task;
                var resultProp = task.GetType().GetProperty("Result");
                finalResult = resultProp?.GetValue(task);
            }

            return new JsonObject
            {
                ["result"] = JsonSerializer.SerializeToNode(finalResult, JsonOptions)
            };
        }
        catch (TargetInvocationException ex)
        {
            var inner = ex.InnerException ?? ex;
            return new JsonObject { ["error"] = inner.Message };
        }
        catch (Exception ex)
        {
            return new JsonObject { ["error"] = ex.Message };
        }
    }

    private static JsonArray BuildGeminiFunctionDeclarations()
    {
        var declarations = new JsonArray();
        var nullabilityCtx = new NullabilityInfoContext();

        foreach (var method in McpToolMethods)
        {
            var description = method.GetCustomAttribute<DescriptionAttribute>()?.Description ?? method.Name;
            var properties = new JsonObject();
            var required = new JsonArray();

            foreach (var param in method.GetParameters())
            {
                var paramDesc = param.GetCustomAttribute<DescriptionAttribute>()?.Description ?? param.Name!;
                properties[param.Name!] = new JsonObject
                {
                    ["type"] = MapSchemaType(param.ParameterType),
                    ["description"] = paramDesc
                };

                var nullability = nullabilityCtx.Create(param);
                var isNullable = Nullable.GetUnderlyingType(param.ParameterType) != null ||
                                 nullability.ReadState == NullabilityState.Nullable;
                if (!param.HasDefaultValue && !isNullable)
                {
                    required.Add(param.Name!);
                }
            }

            var declaration = new JsonObject
            {
                ["name"] = method.Name,
                ["description"] = description
            };

            if (properties.Count > 0)
            {
                var parametersSchema = new JsonObject
                {
                    ["type"] = "OBJECT",
                    ["properties"] = properties
                };
                if (required.Count > 0)
                {
                    parametersSchema["required"] = required;
                }
                declaration["parameters"] = parametersSchema;
            }

            declarations.Add(declaration);
        }

        return declarations;
    }

    private static string MapSchemaType(Type type)
    {
        var core = Nullable.GetUnderlyingType(type) ?? type;
        if (core == typeof(int) || core == typeof(long)) return "INTEGER";
        if (core == typeof(decimal) || core == typeof(double) || core == typeof(float)) return "NUMBER";
        if (core == typeof(bool)) return "BOOLEAN";
        return "STRING";
    }

    private static bool TryGetPropertyCaseInsensitive(JsonElement element, string name, out JsonElement value)
    {
        if (element.TryGetProperty(name, out value))
        {
            return true;
        }

        foreach (var prop in element.EnumerateObject())
        {
            if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                value = prop.Value;
                return true;
            }
        }

        value = default;
        return false;
    }

    private static string? ExtractGeminiErrorMessage(string rawJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            if (doc.RootElement.TryGetProperty("error", out var err) &&
                err.TryGetProperty("message", out var msg))
            {
                return msg.GetString();
            }
        }
        catch
        {
        }

        return null;
    }
}
