using System.ComponentModel.DataAnnotations;
using SmartShop.Api.Data;
using SmartShop.Api.DTOs;
using SmartShop.Api.Mcp;
using SmartShop.Api.Semantic;
using SmartShop.Api.Services;

namespace SmartShop.Api.Agent;

/// <summary>
/// Business logic behind the session-aware MCP tools. Every call is bound to a server-issued AgentRun,
/// updates only that run's working state, and records a receipt of what was actually returned.
/// </summary>
public sealed class AgentToolService(SmartShopDbContext db, ICatalogService catalog, AgentRunStore runs, SemanticRanker ranker, ILogger<AgentToolService>? logger = null)
{
    public const int MaxResults = 10;
    // Distinct products per search page; the candidate pool (below) is separate.
    public const int MaxProducts = 10;
    public const int DefaultProducts = 5;
    private const int AlternativeCandidateLimit = 100;
    // Upper bound of hard-filtered candidates ranked in memory (the whole 40-product catalog fits).
    public const int SemanticCandidateLimit = 100;
    private const decimal MaxPriceRelaxation = 1.10m;

    public Task<AgentSearchResult> SearchAsync(Guid runId, IReadOnlyList<FilterChange>? changes, int limit, CancellationToken cancellationToken, bool excludeShown = false)
    {
        if (limit is < 1 or > MaxProducts)
        {
            throw new ValidationException($"limit must be between 1 and {MaxProducts}.");
        }

        return runs.UpdateAsync(runId, async (run, state, receipts) =>
        {
            var vocabulary = await CatalogVocabulary.LoadAsync(db, cancellationToken);
            var patch = FilterPatcher.Apply(state, changes, run.UserMessage, vocabulary);
            if (!patch.IsValid)
            {
                // Counts and catalog slugs only: error texts can echo model-proposed values derived from user words.
                logger?.LogInformation("search_products {RunId}: rejected errors={ErrorCount} namedCategory={Named} filterCategory={Category}",
                    runId, patch.Errors.Count, string.Join(",", FilterPatcher.NamedCategories(run.UserMessage, vocabulary)), state.Filters.Category ?? "(none)");
                return new AgentSearchResult("rejected", state.FilterVersion, state.Filters, state.Preferences, patch.Errors, null, []);
            }

            state.Filters = patch.Filters;
            state.Preferences = patch.Preferences;
            state.ResetApplied |= patch.ResetApplied;
            if (patch.FiltersChanged || patch.PreferencesChanged)
            {
                state.FilterVersion++;
            }
            if (state.Filters.IsEmpty)
            {
                return new AgentSearchResult("needs_clarification", state.FilterVersion, state.Filters, state.Preferences, [], null, [],
                    DroppedFilters: patch.DroppedFields);
            }

            // 1-2: every hard filter in PostgreSQL first; 3-4: rank only those candidates; 5: one page of distinct products.
            var candidates = await catalog.SearchAsync(state.Filters.ToSearchRequest(SemanticCandidateLimit), cancellationToken);
            RankingResult ranking;
            if (state.Preferences.Count == 0)
            {
                // No soft preferences: deterministic catalog order.
                ranking = new RankingResult(RankingStatus.None, candidates.Select(product => new RankedProduct(product, null)).ToArray(), []);
            }
            else
            {
                try
                {
                    ranking = await ranker.RankAsync(candidates, state.Preferences, cancellationToken);
                }
                catch (EmbeddingUnavailableException)
                {
                    // Reported explicitly; never replaced by an unranked or mock result.
                    return new AgentSearchResult("embedding_unavailable", state.FilterVersion, state.Filters, state.Preferences, [], null, [],
                        "embedding_unavailable", candidates.Count, [], DroppedFilters: patch.DroppedFields);
                }
            }

            // "Show more": the products already shown in this conversation are known to C#, not to the model.
            var shown = excludeShown ? state.PreviousResults.Select(item => item.ProductId).ToHashSet() : [];
            var remaining = ranking.Products.Where(ranked => !shown.Contains(ranked.Product.Id)).ToArray();
            var page = remaining.Take(limit).Select(ToProductItem).ToArray();
            var variantIds = page.SelectMany(item => item.Variants.Select(variant => variant.VariantId)).ToArray();
            var receipt = new ToolReceipt
            {
                ReceiptId = $"{ReceiptTool.Search}-{receipts.Count + 1}",
                Tool = ReceiptTool.Search,
                Sequence = receipts.Count + 1,
                FilterVersion = state.FilterVersion,
                Filters = state.Filters,
                Preferences = new Dictionary<string, string>(state.Preferences),
                Ranking = ranking.Status,
                VariantIds = variantIds,
                ProductIds = page.Select(item => item.ProductId).ToArray()
            };
            receipts.Add(receipt);
            // Diagnostics without user content: catalog slugs, field names and counts only.
            logger?.LogInformation(
                "search_products {RunId}: category={Category} fields={Fields} preferences={PreferenceCount} dropped={Dropped} ranking={Ranking} candidates={Candidates} returned={Returned}",
                runId, state.Filters.Category ?? "(none)", string.Join(",", ActiveFields(state.Filters)), state.Preferences.Count,
                string.Join(",", patch.DroppedFields), ranking.Status, ranking.Products.Count, page.Length);
            return new AgentSearchResult("ok", state.FilterVersion, state.Filters, state.Preferences, [], receipt.ReceiptId, page,
                ranking.Status, ranking.Products.Count, ranking.MissingEmbeddingProductIds,
                shown.Count, page.Length < remaining.Length, patch.DroppedFields);
        }, cancellationToken);
    }

    private static IEnumerable<string> ActiveFields(SearchFilters filters)
    {
        if (filters.Color is not null) yield return "color";
        if (filters.Size is not null) yield return "size";
        if (filters.SizeType is not null) yield return "sizeType";
        if (filters.SizeSystem is not null) yield return "sizeSystem";
        if (filters.TargetAudience is not null) yield return "targetAudience";
        if (filters.MinPrice is not null) yield return "minPrice";
        if (filters.MaxPrice is not null) yield return "maxPrice";
    }

    private static AgentProductItem ToProductItem(RankedProduct ranked) => new(
        ranked.Product.Id, ranked.Product.Name, ranked.Product.CategorySlug, ranked.Product.TargetAudience,
        ranked.Product.Description, ranked.Product.Tags, ranked.Score, ranked.SemanticScore, ranked.LexicalScore,
        ranked.Product.Variants.Select(variant => new AgentVariantOption(
            variant.Id, variant.ColorSlug, variant.ColorNameHe, variant.Size, variant.SizeType, variant.Price, variant.StockQuantity)).ToArray());

    public Task<AgentAlternativesResult> FindAlternativesAsync(Guid runId, string relaxationType, CancellationToken cancellationToken)
    {
        var relaxation = relaxationType?.Trim().ToLowerInvariant();
        if (relaxation is not ("price" or "color"))
        {
            throw new ValidationException("relaxationType must be either 'price' or 'color'.");
        }

        return runs.UpdateAsync(runId, async (run, state, receipts) =>
        {
            var filters = state.Filters;
            // Same guard as search: alternatives must never come from a category other than the one just named.
            var named = FilterPatcher.NamedCategories(run.UserMessage, await CatalogVocabulary.LoadAsync(db, cancellationToken));
            if (named.Count == 1 && filters.Category != named[0])
            {
                throw new ValidationException($"The current message names the category '{named[0]}'. Run search_products with category '{named[0]}' first.");
            }
            if (relaxation == "price" && !filters.MaxPrice.HasValue)
            {
                throw new ValidationException("Price relaxation requires an approved maxPrice.");
            }
            if (relaxation == "color" && filters.Color is null)
            {
                throw new ValidationException("Color relaxation requires an approved color.");
            }

            // Approved filters are never modified; the relaxed constraint lives only in the receipt.
            var result = await FindAlternativesAsync(catalog, filters.ToSearchRequest(MaxResults), relaxation, cancellationToken);
            var items = result.Alternatives
                .SelectMany(alternative => alternative.Product.Variants.Select(variant => new AgentAlternativeItem(
                    ToItem(alternative.Product, variant),
                    alternative.Differences.Single(difference => difference.VariantId == variant.Id))))
                .Take(MaxResults)
                .ToArray();
            var receipt = new ToolReceipt
            {
                ReceiptId = $"{ReceiptTool.Alternatives}-{receipts.Count + 1}",
                Tool = ReceiptTool.Alternatives,
                Sequence = receipts.Count + 1,
                FilterVersion = state.FilterVersion,
                Filters = filters,
                RelaxationType = relaxation,
                AppliedConstraint = result.AppliedConstraint,
                VariantIds = items.Select(item => item.Variant.VariantId).ToArray(),
                ProductIds = items.Select(item => item.Variant.ProductId).Distinct().ToArray()
            };
            receipts.Add(receipt);
            return new AgentAlternativesResult("ok", relaxation, filters, result.AppliedConstraint, receipt.ReceiptId, items);
        }, cancellationToken);
    }

    public Task<AgentPositionResult> GetDetailsAsync(Guid runId, int position, CancellationToken cancellationToken) =>
        runs.UpdateAsync(runId, async (_, state, receipts) =>
        {
            var reference = state.PreviousResults.SingleOrDefault(item => item.Position == position);
            if (reference is null)
            {
                return new AgentPositionResult("unknown_position", position, null, null, null);
            }
            var details = await VariantLookup.FindAsync(db, reference.VariantId, cancellationToken);
            var receipt = AddPositionReceipt(receipts, ReceiptTool.Details, state, reference.VariantId);
            return new AgentPositionResult(details.Status, position, receipt.ReceiptId, details.Product, details.Variant);
        }, cancellationToken);

    public Task<AgentAvailabilityResult> CheckAvailabilityAsync(Guid runId, int position, CancellationToken cancellationToken) =>
        runs.UpdateAsync(runId, async (_, state, receipts) =>
        {
            var reference = state.PreviousResults.SingleOrDefault(item => item.Position == position);
            if (reference is null)
            {
                return new AgentAvailabilityResult("unknown_position", position, null, null, null, null);
            }
            var details = await VariantLookup.FindAsync(db, reference.VariantId, cancellationToken);
            var receipt = AddPositionReceipt(receipts, ReceiptTool.Availability, state, reference.VariantId);
            var status = details.Status == VariantStatus.Found ? "available" : details.Status;
            return new AgentAvailabilityResult(status, position, receipt.ReceiptId, reference.VariantId, details.Variant?.StockQuantity, details.Variant?.Price);
        }, cancellationToken);

    /// <summary>Relaxes exactly one constraint (price up to +10%, or color). Unchanged from Phase 2.</summary>
    public static async Task<FindAlternativesResult> FindAlternativesAsync(ICatalogService catalog, CatalogSearchRequest filters, string relaxation, CancellationToken cancellationToken)
    {
        Validator.ValidateObject(filters, new ValidationContext(filters), validateAllProperties: true);
        var appliedRequest = relaxation == "price"
            ? CopyWithFilters(filters, Math.Min(filters.MaxPrice!.Value * MaxPriceRelaxation, 1_000_000m), filters.Color, filters.Limit)
            : CopyWithFilters(filters, filters.MaxPrice, null, filters.Limit);
        var candidateRequest = CopyWithFilters(filters, appliedRequest.MaxPrice, appliedRequest.Color, AlternativeCandidateLimit);

        var relaxedMatches = await catalog.SearchAsync(candidateRequest, cancellationToken);
        var alternatives = relaxedMatches
            .Select(product =>
            {
                var newVariants = product.Variants.Where(variant => relaxation == "price"
                    ? variant.Price > filters.MaxPrice!.Value
                    : !string.Equals(variant.ColorSlug, filters.Color, StringComparison.OrdinalIgnoreCase)).ToArray();
                var differences = newVariants.Select(variant => CreateDifference(variant, filters, relaxation)).ToArray();
                return new AlternativeProduct(product with { Variants = newVariants }, differences);
            })
            .Where(item => item.Product.Variants.Count > 0)
            .Take(filters.Limit)
            .ToArray();

        return new FindAlternativesResult(relaxation, filters, appliedRequest, alternatives);
    }

    private static ToolReceipt AddPositionReceipt(List<ToolReceipt> receipts, string tool, WorkingState state, int variantId)
    {
        var receipt = new ToolReceipt
        {
            ReceiptId = $"{tool}-{receipts.Count + 1}",
            Tool = tool,
            Sequence = receipts.Count + 1,
            FilterVersion = state.FilterVersion,
            Filters = state.Filters,
            VariantIds = [variantId]
        };
        receipts.Add(receipt);
        return receipt;
    }

    private static AgentVariantItem ToItem(ProductCatalogDto product, ProductVariantDto variant, double? score = null) => new(
        variant.Id, product.Id, product.Name, product.CategorySlug, product.TargetAudience,
        variant.ColorSlug, variant.ColorNameHe, variant.Size, variant.SizeType, variant.Price, variant.StockQuantity,
        product.Description, product.Tags, score);

    private static AlternativeDifference CreateDifference(ProductVariantDto variant, CatalogSearchRequest original, string relaxation)
    {
        if (relaxation == "color")
        {
            return new AlternativeDifference(variant.Id, "color", null, null, original.Color, variant.ColorSlug, null, null);
        }

        var maximum = original.MaxPrice!.Value;
        var amount = variant.Price - maximum;
        var percent = maximum == 0 ? 0 : amount / maximum * 100m;
        return new AlternativeDifference(variant.Id, "price", maximum, variant.Price, null, null, amount, percent);
    }

    private static CatalogSearchRequest CopyWithFilters(CatalogSearchRequest filters, decimal? maxPrice, string? color, int limit) =>
        new()
        {
            Category = filters.Category,
            Color = color,
            Size = filters.Size,
            SizeType = filters.SizeType,
            SizeSystem = filters.SizeSystem,
            TargetAudience = filters.TargetAudience,
            MinPrice = filters.MinPrice,
            MaxPrice = maxPrice,
            Limit = limit
        };
}
