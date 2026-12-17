using System.ComponentModel;
using System.Globalization;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using ModelContextProtocol.Server;
using MonthExpenses.Api.DTOs;
using MonthExpenses.Api.Interfaces;
using MonthExpenses.Api.Models;

namespace MonthExpenses.Api.Mcp;

/// <summary>
/// MCP server tools exposing authenticated MonthExpenses operations to AI clients over /mcp.
/// </summary>
[Authorize(Policy = "McpAccess")]
[McpServerToolType]
public sealed class ExpenseMcpTools(
    ITransactionRepository transactionRepository,
    IBudgetRepository budgetRepository,
    ICategoryRepository categoryRepository,
    IEmiRepository emiRepository,
    IHttpContextAccessor httpContextAccessor)
{
    private int GetCurrentUserId()
    {
        var claim = httpContextAccessor.HttpContext?.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (int.TryParse(claim, out var userId) && userId > 0)
        {
            return userId;
        }

        throw new UnauthorizedAccessException("Authenticated user identity claim is missing.");
    }

    private static string ResolveMonthYear(string? monthYear) =>
        string.IsNullOrWhiteSpace(monthYear)
            ? DateTime.UtcNow.ToString("yyyy-MM")
            : monthYear.Trim();

    private async Task<(int? SubcategoryId, string? SubcategoryName)> ResolveSubcategoryAsync(
        int categoryId,
        string? subcategoryName,
        int userId)
    {
        var trimmed = subcategoryName?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return (null, null);
        }

        var subcat = await transactionRepository.FindSubcategoryByNameAsync(categoryId, trimmed, userId);
        return subcat != null ? (subcat.Id, subcat.Name) : (null, trimmed);
    }

    private static object ProjectTransaction(Transaction t, string? categoryOverride = null) => new
    {
        t.Id,
        t.Type,
        t.Amount,
        t.CategoryId,
        Category = categoryOverride ?? t.CategoryName,
        t.Subcategory,
        t.Date,
        t.Note,
        t.PaymentMethod
    };

    [McpServerTool]
    [Description("Get transactions for the authenticated user with optional month, category, type, payment method, and text filters.")]
    public async Task<object> GetTransactions(
        [Description("Optional month filter in YYYY-MM format (e.g. 2026-12).")] string? monthYear = null,
        [Description("Optional transaction type filter: 'expense' or 'income'.")] string? type = null,
        [Description("Optional category name filter.")] string? category = null,
        [Description("Optional payment method filter (e.g. UPI, Cash, Card).")] string? paymentMethod = null,
        [Description("Optional search keyword matched against notes or category.")] string? search = null)
    {
        var userId = GetCurrentUserId();
        var items = await transactionRepository.GetTransactionsAsync(new TransactionFilterParams
        {
            MonthYear = monthYear,
            Type = type,
            Category = category,
            Payment = paymentMethod,
            Search = search,
            SortBy = "date-desc",
            UserId = userId
        });

        return items.Select(t => ProjectTransaction(t)).ToList();
    }

    [McpServerTool]
    [Description("Create a new expense or income transaction for the authenticated user.")]
    public async Task<object> AddTransaction(
        [Description("Transaction type: 'expense' or 'income'.")] string type,
        [Description("Positive transaction amount.")] decimal amount,
        [Description("Existing category name (e.g. Food, Transport, Salary).")] string categoryName,
        [Description("Transaction date in YYYY-MM-DD format. Defaults to today (UTC) if omitted.")] string? date = null,
        [Description("Optional subcategory name.")] string? subcategoryName = null,
        [Description("Optional note or description.")] string? note = null,
        [Description("Payment method such as UPI, Cash, or Card. Defaults to UPI.")] string paymentMethod = "UPI")
    {
        var userId = GetCurrentUserId();
        var normalizedType = type.Trim().ToLowerInvariant();
        if (normalizedType is not ("expense" or "income"))
        {
            throw new ArgumentException("Type must be 'expense' or 'income'.", nameof(type));
        }

        if (amount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Amount must be greater than zero.");
        }

        var category = await transactionRepository.FindCategoryByNameAsync(categoryName.Trim(), userId)
            ?? throw new ArgumentException($"Category '{categoryName}' was not found.", nameof(categoryName));

        var (subcategoryId, resolvedSubcategory) = await ResolveSubcategoryAsync(category.Id, subcategoryName, userId);

        var transaction = new Transaction
        {
            Id = Guid.NewGuid().ToString("N"),
            Type = normalizedType,
            Amount = amount,
            CategoryId = category.Id,
            SubcategoryId = subcategoryId,
            Subcategory = resolvedSubcategory,
            Date = string.IsNullOrWhiteSpace(date) ? DateTime.UtcNow.ToString("yyyy-MM-dd") : date.Trim(),
            Note = note?.Trim(),
            PaymentMethod = string.IsNullOrWhiteSpace(paymentMethod) ? "UPI" : paymentMethod.Trim(),
            CreatedBy = userId,
            CreatedDate = DateTime.UtcNow,
            IsDeleted = 0
        };

        var created = await transactionRepository.CreateTransactionAsync(transaction);
        return ProjectTransaction(created, category.Name);
    }

    [McpServerTool]
    [Description("Update an existing transaction by ID for the authenticated user. Only supplied fields are modified.")]
    public async Task<object> UpdateTransaction(
        [Description("The transaction ID to update.")] string id,
        [Description("Optional updated type: 'expense' or 'income'.")] string? type = null,
        [Description("Optional updated positive amount.")] decimal? amount = null,
        [Description("Optional updated category name.")] string? categoryName = null,
        [Description("Optional updated date in YYYY-MM-DD format.")] string? date = null,
        [Description("Optional updated subcategory name.")] string? subcategoryName = null,
        [Description("Optional updated note.")] string? note = null,
        [Description("Optional updated payment method (e.g. UPI, Cash, Card).")] string? paymentMethod = null)
    {
        var userId = GetCurrentUserId();
        var transaction = await transactionRepository.GetTransactionByIdAsync(id.Trim(), userId)
            ?? throw new KeyNotFoundException($"Transaction '{id}' was not found.");

        if (!string.IsNullOrWhiteSpace(type))
        {
            var normalizedType = type.Trim().ToLowerInvariant();
            if (normalizedType is not ("expense" or "income"))
            {
                throw new ArgumentException("Type must be 'expense' or 'income'.", nameof(type));
            }
            transaction.Type = normalizedType;
        }

        if (amount.HasValue)
        {
            if (amount.Value <= 0)
            {
                throw new ArgumentOutOfRangeException(nameof(amount), "Amount must be greater than zero.");
            }
            transaction.Amount = amount.Value;
        }

        string? resolvedCategoryName = null;
        if (!string.IsNullOrWhiteSpace(categoryName))
        {
            var category = await transactionRepository.FindCategoryByNameAsync(categoryName.Trim(), userId)
                ?? throw new ArgumentException($"Category '{categoryName}' was not found.", nameof(categoryName));
            transaction.CategoryId = category.Id;
            resolvedCategoryName = category.Name;
        }

        if (subcategoryName != null)
        {
            var (subcategoryId, resolvedSubcategory) = await ResolveSubcategoryAsync(transaction.CategoryId, subcategoryName, userId);
            transaction.SubcategoryId = subcategoryId;
            transaction.Subcategory = resolvedSubcategory;
        }

        if (!string.IsNullOrWhiteSpace(date))
        {
            transaction.Date = date.Trim();
        }

        if (note != null)
        {
            transaction.Note = note.Trim();
        }

        if (!string.IsNullOrWhiteSpace(paymentMethod))
        {
            transaction.PaymentMethod = paymentMethod.Trim();
        }

        transaction.UpdatedBy = userId;
        transaction.UpdatedDate = DateTime.UtcNow;

        var updated = await transactionRepository.UpdateTransactionAsync(transaction);
        return ProjectTransaction(updated, resolvedCategoryName);
    }

    [McpServerTool]
    [Description("Delete a transaction by ID for the authenticated user.")]
    public async Task<object> DeleteTransaction(
        [Description("The transaction ID to delete.")] string id)
    {
        var userId = GetCurrentUserId();
        var deleted = await transactionRepository.DeleteTransactionAsync(id.Trim(), userId);
        if (!deleted)
        {
            throw new KeyNotFoundException($"Transaction '{id}' was not found.");
        }

        return new
        {
            deleted = true,
            id = id.Trim(),
            message = $"Transaction '{id.Trim()}' deleted successfully."
        };
    }

    [McpServerTool]
    [Description("Get monthly income, expense, net balance, budget usage, and category breakdown for a month.")]
    public async Task<MonthlySummaryDto> GetMonthlySummary(
        [Description("Month in YYYY-MM format. Defaults to current UTC month if omitted.")] string? monthYear = null)
    {
        var userId = GetCurrentUserId();
        return await transactionRepository.GetMonthlySummaryAsync(ResolveMonthYear(monthYear), userId);
    }

    [McpServerTool]
    [Description("Get weekly income, expense, daily breakdown, and week-over-week comparison.")]
    public async Task<WeeklySummaryDto> GetWeeklySummary(
        [Description("Any date inside the target week in YYYY-MM-DD format. Defaults to today (UTC) if omitted.")] string? date = null)
    {
        var userId = GetCurrentUserId();
        var targetDate = !string.IsNullOrWhiteSpace(date) &&
                         DateTime.TryParse(date.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.None, out var parsed)
            ? parsed.Date
            : DateTime.UtcNow.Date;

        return await transactionRepository.GetWeeklySummaryAsync(targetDate, userId);
    }

    [McpServerTool]
    [Description("Get yearly financial summary including savings rate, monthly breakdown, and top categories.")]
    public async Task<YearlySummaryDto> GetYearlySummary(
        [Description("4-digit year (e.g. 2026). Defaults to current UTC year if omitted.")] int? year = null)
    {
        var userId = GetCurrentUserId();
        return await transactionRepository.GetYearlySummaryAsync(year ?? DateTime.UtcNow.Year, userId);
    }

    [McpServerTool]
    [Description("List available categories and subcategories for the authenticated user.")]
    public async Task<IEnumerable<CategoryDto>> GetCategories(
        [Description("Optional type filter: 'expense' or 'income'.")] string? type = null)
    {
        var userId = GetCurrentUserId();
        return await categoryRepository.GetCategoriesAsync(type, userId);
    }

    [McpServerTool]
    [Description("Create a new custom expense or income category for the authenticated user.")]
    public async Task<CategoryDto> CreateCategory(
        [Description("Category name (max 50 characters).")] string name,
        [Description("Category type: 'expense' or 'income'. Defaults to 'expense'.")] string type = "expense",
        [Description("Optional Lucide icon name (e.g. Sparkles, Utensils, Car). Defaults to Sparkles.")] string iconName = "Sparkles",
        [Description("Optional hex color code (e.g. #6366f1). Defaults to #6366f1.")] string color = "#6366f1")
    {
        var userId = GetCurrentUserId();
        var cleanName = name.Trim();
        var cleanType = type.Trim().ToLowerInvariant();
        if (string.IsNullOrWhiteSpace(cleanName))
        {
            throw new ArgumentException("Category name is required.", nameof(name));
        }

        if (cleanType is not ("expense" or "income"))
        {
            throw new ArgumentException("Type must be 'expense' or 'income'.", nameof(type));
        }

        if (await categoryRepository.CategoryExistsAsync(cleanName, cleanType, userId))
        {
            throw new InvalidOperationException($"Category '{cleanName}' already exists for {cleanType}.");
        }

        var created = await categoryRepository.CreateCategoryAsync(new Category
        {
            Name = cleanName,
            Type = cleanType,
            IconName = string.IsNullOrWhiteSpace(iconName) ? "Sparkles" : iconName.Trim(),
            Color = string.IsNullOrWhiteSpace(color) ? "#6366f1" : color.Trim(),
            IsDefault = false,
            UserId = userId,
            CreatedBy = userId,
            CreatedDate = DateTime.UtcNow,
            IsDeleted = 0
        });

        return new CategoryDto
        {
            Id = created.Id,
            Name = created.Name,
            Type = created.Type,
            IconName = created.IconName,
            Color = created.Color,
            IsDefault = created.IsDefault,
            UserId = created.UserId,
            CreatedBy = created.CreatedBy,
            Subcategories = []
        };
    }

    [McpServerTool]
    [Description("Get the configured monthly budget for the specified month.")]
    public async Task<object> GetBudget(
        [Description("Month in YYYY-MM format. Defaults to current UTC month if omitted.")] string? monthYear = null)
    {
        var userId = GetCurrentUserId();
        var budget = await budgetRepository.GetBudgetAsync(ResolveMonthYear(monthYear), userId);
        return new
        {
            budget.Id,
            budget.MonthYear,
            budget.Amount,
            budget.UpdatedAt
        };
    }

    [McpServerTool]
    [Description("Set or update the monthly budget amount for a specified month.")]
    public async Task<object> SetBudget(
        [Description("Non-negative monthly budget amount.")] decimal amount,
        [Description("Month in YYYY-MM format. Defaults to current UTC month if omitted.")] string? monthYear = null)
    {
        if (amount < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(amount), "Budget amount cannot be negative.");
        }

        var userId = GetCurrentUserId();
        var budget = await budgetRepository.SetBudgetAsync(ResolveMonthYear(monthYear), amount, userId);
        return new
        {
            budget.Id,
            budget.MonthYear,
            budget.Amount,
            budget.UpdatedAt
        };
    }

    [McpServerTool]
    [Description("Withdraw remaining or specified surplus balance as a cash checkout expense for a month.")]
    public async Task<object> CashCheckout(
        [Description("Month in YYYY-MM format. Defaults to current UTC month if omitted.")] string? monthYear = null,
        [Description("Optional cash checkout amount. Defaults to full remaining net balance if omitted.")] decimal? amount = null)
    {
        var userId = GetCurrentUserId();
        var result = await budgetRepository.CashCheckoutAsync(ResolveMonthYear(monthYear), amount, userId);
        if (!result.Success)
        {
            throw new InvalidOperationException(result.Message);
        }

        return new
        {
            result.Success,
            result.Message,
            result.Amount,
            Transaction = result.Transaction != null ? ProjectTransaction(result.Transaction) : null
        };
    }

    [McpServerTool]
    [Description("Carry over remaining or specified surplus balance from a month into next month's opening balance.")]
    public async Task<object> RolloverBalance(
        [Description("Source month in YYYY-MM format. Defaults to current UTC month if omitted.")] string? monthYear = null,
        [Description("Optional rollover amount. Defaults to full remaining net balance if omitted.")] decimal? amount = null)
    {
        var userId = GetCurrentUserId();
        var result = await budgetRepository.RolloverBalanceAsync(ResolveMonthYear(monthYear), amount, userId);
        if (!result.Success)
        {
            throw new InvalidOperationException(result.Message);
        }

        return new
        {
            result.Success,
            result.Message,
            result.Amount,
            result.NextMonth,
            TransferOutTx = result.TransferOutTx != null ? ProjectTransaction(result.TransferOutTx) : null,
            OpeningIncomeTx = result.OpeningIncomeTx != null ? ProjectTransaction(result.OpeningIncomeTx) : null
        };
    }

    [McpServerTool]
    [Description("List active EMIs and loans with paid and remaining amounts for the authenticated user.")]
    public async Task<IEnumerable<EmiDto>> GetEmis()
    {
        var userId = GetCurrentUserId();
        return await emiRepository.GetEmisAsync(userId);
    }
}
