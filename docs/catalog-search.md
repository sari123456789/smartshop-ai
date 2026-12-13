# Catalog search limitation

The current catalog search applies hard filters in PostgreSQL, orders matching products alphabetically by name and ID, then takes the requested limit (40 by default, maximum 100). Matching variants are queried afterward and projected into the product DTOs.

This is suitable for the current deterministic REST catalog search, but the limit and alphabetical ordering are not a semantic ranking strategy. If this result is later used to supply candidates for semantic retrieval or RAG, relevant products could be excluded before a relevance ranker sees them. Future retrieval should keep hard filters, candidate-pool size, semantic ranking, and the final response limit as separate steps. No embeddings, RAG, or semantic ranking are implemented in this phase.