using InboxIntelligence.Data;
using InboxIntelligence.Models;
using Microsoft.EntityFrameworkCore;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace InboxIntelligence.Repositories
{
    public class EmailRepository : IEmailRepository
    {
        private readonly InboxIntelligenceDbContext _dbContext;

        public EmailRepository(InboxIntelligenceDbContext dbContext)
        {
            _dbContext = dbContext;
        }

        public async Task<HashSet<string>> GetExistingMessageIdsAsync(IEnumerable<string> messageIds, CancellationToken cancellationToken = default)
        {
            var ids = messageIds
                .Where(id => !string.IsNullOrWhiteSpace(id))
                .Distinct()
                .ToList();

            if (ids.Count == 0)
                return new HashSet<string>(StringComparer.Ordinal);

            var existingIds = await _dbContext.Emails
                .AsNoTracking()
                .Where(e => ids.Contains(e.ExternalMessageId))
                .Select(e => e.ExternalMessageId)
                .ToListAsync(cancellationToken);

            return new HashSet<string>(existingIds, StringComparer.Ordinal);
        }

        public async Task AddRangeAsync(IEnumerable<Email> emails, IEnumerable<ContactEmail> contactEmails, CancellationToken cancellationToken = default)
        {
            var emailList = emails.ToList();

            if (emailList.Count == 0) { return; }

            await _dbContext.Emails.AddRangeAsync(emailList, cancellationToken);
            await _dbContext.ContactEmails.AddRangeAsync(contactEmails, cancellationToken);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        public Task<List<Email>> GetEmailsPendingEmbeddingAsync(int batchSize, CancellationToken cancellationToken = default)
        {
            return _dbContext.Emails.Where(e => e.Embedding == null && e.EmbeddingFailureCount < 3)
                                    .OrderBy(e => e.SentAt)
                                    .Take(batchSize)
                                    .ToListAsync(cancellationToken);
        }

        public async Task SaveEmbeddingAsync(Email email, float[] embedding, CancellationToken cancellationToken = default)
        {
            email.Embedding = new Pgvector.Vector(embedding);
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        public async Task<List<Email>> GetSimilarEmailsAsync(
                                        float[] queryEmbedding,
                                        string? contact,
                                        DateTime? startDate,
                                        DateTime? endDate,
                                        int topK,
                                        CancellationToken cancellationToken = default)
        {
            var vector = new Vector(queryEmbedding);

            var query = _dbContext.Emails.AsNoTracking().Where(e => e.Embedding != null);

            if (startDate.HasValue) query = query.Where(e => e.SentAt >= startDate.Value);
            if (endDate.HasValue) query = query.Where(e => e.SentAt <= endDate.Value);

            if (!string.IsNullOrWhiteSpace(contact))
            {
                query = FilterByContact(query, contact);
            }

            var result = await query.OrderBy(e => e.Embedding!.CosineDistance(vector))
                                    .Take(topK)
                                    .ToListAsync(cancellationToken);

            return result;
        }

        public async Task<List<Email>> GetEmailsByKeywordAsync(
                                        string userQuery,
                                        string? contact,
                                        DateTime? startDate,
                                        DateTime? endDate,
                                        int topK,
                                        CancellationToken cancellationToken = default)
        {
            if (string.IsNullOrWhiteSpace(userQuery))
                return [];

            // Gemini supplies ordinary natural-language text, not PostgreSQL tsquery
            // syntax. WebSearchToTsQuery safely parses words, quoted phrases, OR,
            // and negation without requiring the model to know PostgreSQL operators.
            var searchText = userQuery.Trim();

            var query = _dbContext.Emails.AsNoTracking();

            if (startDate.HasValue) query = query.Where(e => e.SentAt >= startDate.Value);
            if (endDate.HasValue) query = query.Where(e => e.SentAt <= endDate.Value);

            if (!string.IsNullOrWhiteSpace(contact))
            {
                query = FilterByContact(query, contact);
            }

            var keywordQuery = query
                                .Where(e => EF.Functions
                                    .ToTsVector("english", e.Subject + " " + e.Body)
                                    .Matches(EF.Functions.WebSearchToTsQuery("english", searchText)))
                                .OrderByDescending(e => EF.Functions
                                    .ToTsVector("english", e.Subject + " " + e.Body)
                                    .Rank(EF.Functions.WebSearchToTsQuery("english", searchText)))
                                .Take(topK);

            return await keywordQuery.ToListAsync(cancellationToken);
        }

        public async Task<List<Email>> GetConversationEmailsAsync(string conversationId, DateTime? startDate, DateTime? endDate, int limit, CancellationToken cancellationToken = default)
        {
            var query = _dbContext.Emails
                            .AsNoTracking()
                            .Where(e => e.ConversationId == conversationId);

            if (startDate.HasValue) query = query.Where(e => e.SentAt >= startDate.Value);
            if (endDate.HasValue) query = query.Where(e => e.SentAt <= endDate.Value);

            return await query.OrderByDescending(e => e.SentAt).Take(limit).ToListAsync(cancellationToken);
        }

        public async Task IncrementEmbeddingFailureCountAsync(Email email, CancellationToken cancellationToken = default)
        {
            email.EmbeddingFailureCount++;
            await _dbContext.SaveChangesAsync(cancellationToken);
        }

        public async Task<List<Email>> GetEmailsByContactAsync(string contact, DateTime? startDate, DateTime? endDate, int limit = 50, CancellationToken cancellationToken = default)
        {
            var query = _dbContext.Emails
                .AsNoTracking();

            query = FilterByContact(query, contact);

            if (startDate.HasValue)
                query = query.Where(e => e.SentAt >= startDate.Value);

            if (endDate.HasValue)
                query = query.Where(e => e.SentAt <= endDate.Value);

            return await query
                .OrderByDescending(e => e.SentAt)
                .Take(limit)
                .ToListAsync(cancellationToken);
        }

        private IQueryable<Email> FilterByContact(
            IQueryable<Email> query,
            string contact)
        {
            var terms = contact.Split(
                ' ',
                StringSplitOptions.RemoveEmptyEntries |
                StringSplitOptions.TrimEntries);

            if (terms.Length == 0)
                return query.Where(_ => false);

            IQueryable<Email>? matchingEmails = null;

            foreach (var term in terms)
            {
                var pattern = $"%{term}%";

                var matches = query.Where(e =>
                    _dbContext.ContactEmails.Any(ce =>
                        ce.EmailId == e.Id &&
                        EF.Functions.ILike(ce.EmailAddress, pattern)));

                matchingEmails = matchingEmails == null
                    ? matches
                    : matchingEmails.Union(matches);
            }

            return matchingEmails!;
        }
    }
}