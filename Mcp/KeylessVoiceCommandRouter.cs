using System.Globalization;
using System.Text.RegularExpressions;
using MonthExpenses.Api.DTOs;

namespace MonthExpenses.Api.Mcp;

public sealed record KeylessVoiceExecutionResult(
    string Reply,
    List<string> ActionsExecuted,
    bool DataChanged,
    bool CategoriesChanged);

/// <summary>
/// Built-in keyless natural-language router that translates English/Tanglish voice commands
/// directly into ExpenseMcpTools invocations without requiring an external Gemini API key.
/// </summary>
public static partial class KeylessVoiceCommandRouter
{
    private static readonly Dictionary<string, string[]> CategorySynonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Food"] = ["food", "lunch", "dinner", "breakfast", "snack", "snacks", "tea", "coffee", "hotel", "restaurant", "zomato", "swiggy", "biryani", "meal", "meals", "tiffin"],
        ["Transport"] = ["transport", "petrol", "diesel", "fuel", "uber", "ola", "rapido", "auto", "bus", "train", "metro", "cab", "taxi", "bike", "travel", "toll"],
        ["Shopping"] = ["shopping", "shop", "grocery", "groceries", "amazon", "flipkart", "clothes", "dress", "shoes", "supermarket", "mart", "vegetables"],
        ["Rent"] = ["rent", "house", "room", "pg", "hostel"],
        ["Bills"] = ["bill", "bills", "electricity", "eb", "water", "gas", "wifi", "internet", "broadband", "recharge", "mobile", "postpaid", "dth"],
        ["Due"] = ["due", "emi", "loan", "cheetu", "installment", "credit"],
        ["Entertainment"] = ["entertainment", "movie", "cinema", "netflix", "spotify", "prime", "game", "outing"],
        ["Health"] = ["health", "medical", "medicine", "doctor", "hospital", "pharmacy", "clinic"],
        ["Salary"] = ["salary", "paycheck", "wage", "stipend", "payroll"],
        ["Freelance"] = ["freelance", "client", "project", "consulting"],
        ["Investment"] = ["investment", "dividend", "interest", "mutual", "stock", "sip"],
        ["Other"] = ["other", "misc", "miscellaneous"]
    };

    public static async Task<KeylessVoiceExecutionResult> ExecuteAsync(
        ExpenseMcpTools mcpTools,
        string command,
        string activeMonth)
    {
        var text = command.Trim();
        var lower = text.ToLowerInvariant();
        var monthYear = ResolveTargetMonth(lower, activeMonth);

        // 1. Delete latest transaction
        if (ContainsAny(lower, "delete last", "remove last", "undo last"))
        {
            return await HandleDeleteLastAsync(mcpTools, monthYear);
        }

        // 2. Rollover balance to next month
        if (ContainsAny(lower, "rollover", "carry over", "next month opening"))
        {
            var amount = ExtractFirstPositiveAmount(lower);
            await mcpTools.RolloverBalance(monthYear, amount);
            return new KeylessVoiceExecutionResult(
                $"Rolled over balance from {monthYear} to next month's opening balance.",
                [nameof(ExpenseMcpTools.RolloverBalance)],
                DataChanged: true,
                CategoriesChanged: false);
        }

        // 3. Cash checkout
        if (ContainsAny(lower, "cash checkout", "checkout cash"))
        {
            var amount = ExtractFirstPositiveAmount(lower);
            await mcpTools.CashCheckout(monthYear, amount);
            return new KeylessVoiceExecutionResult(
                $"Completed cash checkout for {monthYear}.",
                [nameof(ExpenseMcpTools.CashCheckout)],
                DataChanged: true,
                CategoriesChanged: false);
        }

        // 4. Budget set or get
        if (lower.Contains("budget", StringComparison.OrdinalIgnoreCase))
        {
            var amount = ExtractFirstPositiveAmount(lower);
            if (amount.HasValue && ContainsAny(lower, "set", "update", "change", "fix", "make"))
            {
                await mcpTools.SetBudget(amount.Value, monthYear);
                return new KeylessVoiceExecutionResult(
                    $"Monthly budget for {monthYear} set to ₹{amount.Value:N0}.",
                    [nameof(ExpenseMcpTools.SetBudget)],
                    DataChanged: true,
                    CategoriesChanged: false);
            }

            if (!ContainsAny(lower, "add expense", "spent", "paid"))
            {
                var summary = await mcpTools.GetMonthlySummary(monthYear);
                return new KeylessVoiceExecutionResult(
                    $"For {monthYear}, your budget limit is ₹{summary.BudgetLimit:N0}, spent ₹{summary.TotalExpense:N0}, and remaining budget is ₹{summary.BudgetLeft:N0}.",
                    [nameof(ExpenseMcpTools.GetMonthlySummary)],
                    DataChanged: false,
                    CategoriesChanged: false);
            }
        }

        // 5. Create custom category
        var createCategoryMatch = CreateCategoryRegex().Match(text);
        if (createCategoryMatch.Success)
        {
            var catName = createCategoryMatch.Groups[1].Value.Trim();
            var catType = lower.Contains("income") ? "income" : "expense";
            var created = await mcpTools.CreateCategory(catName, catType);
            return new KeylessVoiceExecutionResult(
                $"Created new {created.Type} category {created.Name}.",
                [nameof(ExpenseMcpTools.CreateCategory)],
                DataChanged: true,
                CategoriesChanged: true);
        }

        // 6. Add transaction if an amount is present and not explicitly asking for a yearly summary
        var parsedAmount = ExtractTransactionAmount(lower);
        var looksLikeAdd = parsedAmount.HasValue &&
            !ContainsAny(lower, "yearly summary", "annual summary", "summary", "how much did i", "total expense", "total income", "show emis", "list categories");

        if (looksLikeAdd && parsedAmount.HasValue)
        {
            return await HandleAddTransactionAsync(mcpTools, text, lower, parsedAmount.Value);
        }

        // 7. Weekly summary
        if (ContainsAny(lower, "weekly", "this week", "week summary", "week report", "last 7 days"))
        {
            var weekly = await mcpTools.GetWeeklySummary();
            return new KeylessVoiceExecutionResult(
                $"This week ({weekly.FormattedRange}), income is ₹{weekly.TotalIncome:N0}, expenses are ₹{weekly.TotalExpense:N0}, and daily average is ₹{weekly.DailyAverage:N0}.",
                [nameof(ExpenseMcpTools.GetWeeklySummary)],
                DataChanged: false,
                CategoriesChanged: false);
        }

        // 8. Yearly summary
        if (ContainsAny(lower, "yearly", "annual", "this year", "year summary", "savings rate"))
        {
            var year = ExtractFourDigitYear(lower) ?? DateTime.UtcNow.Year;
            var yearly = await mcpTools.GetYearlySummary(year);
            return new KeylessVoiceExecutionResult(
                $"In {yearly.Year}, income is ₹{yearly.TotalIncome:N0}, expenses are ₹{yearly.TotalExpense:N0}, and net savings are ₹{yearly.NetSavings:N0} ({yearly.SavingsRate:0.#}% savings rate).",
                [nameof(ExpenseMcpTools.GetYearlySummary)],
                DataChanged: false,
                CategoriesChanged: false);
        }

        // 9. EMIs / Loans / Cheetu
        if (ContainsAny(lower, "emi", "emis", "loan", "loans", "cheetu", "dues"))
        {
            var emis = (await mcpTools.GetEmis()).ToList();
            if (emis.Count == 0)
            {
                return new KeylessVoiceExecutionResult(
                    "You have no active EMIs or loans right now.",
                    [nameof(ExpenseMcpTools.GetEmis)],
                    DataChanged: false,
                    CategoriesChanged: false);
            }

            var totalRemaining = emis.Sum(e => e.RemainingAmount);
            var topNames = string.Join(", ", emis.Take(3).Select(e => $"{e.Name} (₹{e.RemainingAmount:N0} left)"));
            return new KeylessVoiceExecutionResult(
                $"You have {emis.Count} active EMIs totaling ₹{totalRemaining:N0} remaining: {topNames}.",
                [nameof(ExpenseMcpTools.GetEmis)],
                DataChanged: false,
                CategoriesChanged: false);
        }

        // 10. Categories list
        if (ContainsAny(lower, "categories", "category list", "show category"))
        {
            var cats = (await mcpTools.GetCategories()).ToList();
            var names = string.Join(", ", cats.Take(8).Select(c => c.Name));
            return new KeylessVoiceExecutionResult(
                $"You have {cats.Count} categories including {names}.",
                [nameof(ExpenseMcpTools.GetCategories)],
                DataChanged: false,
                CategoriesChanged: false);
        }

        // 11. Transactions list
        if (ContainsAny(lower, "transactions", "transaction", "history", "recent", "expenses list"))
        {
            var summary = await mcpTools.GetMonthlySummary(monthYear);
            return new KeylessVoiceExecutionResult(
                $"You have {summary.TotalTransactions} transactions in {monthYear}. Total spent is ₹{summary.TotalExpense:N0} and income is ₹{summary.TotalIncome:N0}.",
                [nameof(ExpenseMcpTools.GetMonthlySummary)],
                DataChanged: false,
                CategoriesChanged: false);
        }

        // 12. Monthly summary (default read query)
        if (ContainsAny(lower, "summary", "balance", "spent", "spending", "income", "expense", "evlo", "status", "report", "month", "total"))
        {
            var summary = await mcpTools.GetMonthlySummary(monthYear);
            return new KeylessVoiceExecutionResult(
                $"For {summary.MonthYear}, income is ₹{summary.TotalIncome:N0}, expenses are ₹{summary.TotalExpense:N0}, and net balance is ₹{summary.NetBalance:N0}.",
                [nameof(ExpenseMcpTools.GetMonthlySummary)],
                DataChanged: false,
                CategoriesChanged: false);
        }

        return new KeylessVoiceExecutionResult(
            "I couldn't understand that command. Try saying: Add 150 for food via UPI, Show monthly summary, Set budget 30000, or Show my EMIs.",
            [],
            DataChanged: false,
            CategoriesChanged: false);
    }

    private static async Task<KeylessVoiceExecutionResult> HandleDeleteLastAsync(
        ExpenseMcpTools mcpTools,
        string monthYear)
    {
        var result = await mcpTools.GetTransactions(monthYear: monthYear);
        if (result is IEnumerable<object> list)
        {
            var first = list.FirstOrDefault();
            var idProp = first?.GetType().GetProperty("Id");
            var txId = idProp?.GetValue(first)?.ToString();
            if (!string.IsNullOrWhiteSpace(txId))
            {
                await mcpTools.DeleteTransaction(txId);
                return new KeylessVoiceExecutionResult(
                    $"Deleted your latest transaction in {monthYear}.",
                    [nameof(ExpenseMcpTools.GetTransactions), nameof(ExpenseMcpTools.DeleteTransaction)],
                    DataChanged: true,
                    CategoriesChanged: false);
            }
        }

        return new KeylessVoiceExecutionResult(
            $"No transactions found to delete in {monthYear}.",
            [nameof(ExpenseMcpTools.GetTransactions)],
            DataChanged: false,
            CategoriesChanged: false);
    }

    private static async Task<KeylessVoiceExecutionResult> HandleAddTransactionAsync(
        ExpenseMcpTools mcpTools,
        string rawText,
        string lower,
        decimal amount)
    {
        var txType = ContainsAny(lower, "income", "salary", "received", "earned", "bonus", "credited", "credit income", "refund", "opening balance")
            ? "income"
            : "expense";

        var paymentMethod = lower.Contains("cash")
            ? "Cash"
            : ContainsAny(lower, "card", "credit card", "debit card")
                ? "Card"
                : "UPI";

        var date = ContainsAny(lower, "yesterday", "nethu")
            ? DateTime.UtcNow.AddDays(-1).ToString("yyyy-MM-dd")
            : DateTime.UtcNow.ToString("yyyy-MM-dd");

        var isoMatch = IsoDateRegex().Match(lower);
        if (isoMatch.Success)
        {
            date = isoMatch.Value;
        }

        var availableCategories = (await mcpTools.GetCategories(txType)).ToList();
        if (availableCategories.Count == 0)
        {
            availableCategories = (await mcpTools.GetCategories()).ToList();
        }

        var matchedCategory = ResolveBestCategory(lower, availableCategories, txType);
        string? matchedSubcategory = null;

        if (matchedCategory != null)
        {
            matchedSubcategory = matchedCategory.Subcategories
                .FirstOrDefault(s => ContainsWholeWord(lower, s.Name.ToLowerInvariant()))
                ?.Name;
        }

        var categoryName = matchedCategory?.Name
            ?? throw new InvalidOperationException($"No {txType} category found for your account.");

        await mcpTools.AddTransaction(
            type: txType,
            amount: amount,
            categoryName: categoryName,
            date: date,
            subcategoryName: matchedSubcategory,
            note: rawText.Length > 180 ? rawText[..180] : rawText,
            paymentMethod: paymentMethod);

        return new KeylessVoiceExecutionResult(
            $"Added {txType} of ₹{amount:N0} under {categoryName} via {paymentMethod}.",
            [nameof(ExpenseMcpTools.GetCategories), nameof(ExpenseMcpTools.AddTransaction)],
            DataChanged: true,
            CategoriesChanged: false);
    }

    private static CategoryDto? ResolveBestCategory(string lower, List<CategoryDto> categories, string txType)
    {
        // 1. Direct match against user's category names
        var direct = categories.FirstOrDefault(c => ContainsWholeWord(lower, c.Name.ToLowerInvariant()));
        if (direct != null) return direct;

        // 2. Match via synonym dictionary onto user's categories
        foreach (var (canonicalName, keywords) in CategorySynonyms)
        {
            if (keywords.Any(k => ContainsWholeWord(lower, k)))
            {
                var matched = categories.FirstOrDefault(c =>
                    string.Equals(c.Name, canonicalName, StringComparison.OrdinalIgnoreCase));
                if (matched != null) return matched;
            }
        }

        // 3. Fallback to Other / Miscellaneous / first available category of that type
        return categories.FirstOrDefault(c => c.Name.Equals("Other", StringComparison.OrdinalIgnoreCase) && c.Type == txType)
            ?? categories.FirstOrDefault(c => c.Type == txType)
            ?? categories.FirstOrDefault();
    }

    private static string ResolveTargetMonth(string lower, string activeMonth)
    {
        if (ContainsAny(lower, "last month", "previous month"))
        {
            if (DateTime.TryParseExact(activeMonth + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
            {
                return d.AddMonths(-1).ToString("yyyy-MM");
            }
        }
        else if (ContainsAny(lower, "this month", "current month"))
        {
            return DateTime.UtcNow.ToString("yyyy-MM");
        }

        return string.IsNullOrWhiteSpace(activeMonth) ? DateTime.UtcNow.ToString("yyyy-MM") : activeMonth;
    }

    private static decimal? ExtractTransactionAmount(string lower)
    {
        // Avoid treating a spoken YYYY-MM-DD date or 4-digit year alone as the transaction amount
        var withoutDates = IsoDateRegex().Replace(lower, " ");
        return ExtractFirstPositiveAmount(withoutDates);
    }

    private static decimal? ExtractFirstPositiveAmount(string text)
    {
        foreach (Match match in NumberRegex().Matches(text))
        {
            var raw = match.Value.Replace(",", "");
            if (decimal.TryParse(raw, NumberStyles.Number, CultureInfo.InvariantCulture, out var val) && val > 0)
            {
                return val;
            }
        }
        return null;
    }

    private static int? ExtractFourDigitYear(string text)
    {
        var match = YearRegex().Match(text);
        return match.Success && int.TryParse(match.Value, out var year) ? year : null;
    }

    private static bool ContainsAny(string haystack, params string[] needles) =>
        needles.Any(n => haystack.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsWholeWord(string text, string word)
    {
        if (string.IsNullOrWhiteSpace(word)) return false;
        return Regex.IsMatch(text, $@"\b{Regex.Escape(word)}\b", RegexOptions.IgnoreCase);
    }

    [GeneratedRegex(@"(?:create|add|new)\s+category\s+([a-zA-Z0-9\s&-]{2,40})", RegexOptions.IgnoreCase)]
    private static partial Regex CreateCategoryRegex();

    [GeneratedRegex(@"\b\d{4}-\d{2}-\d{2}\b")]
    private static partial Regex IsoDateRegex();

    [GeneratedRegex(@"\b(20\d{2})\b")]
    private static partial Regex YearRegex();

    [GeneratedRegex(@"\d+(?:,\d{3})*(?:\.\d{1,2})?")]
    private static partial Regex NumberRegex();
}
