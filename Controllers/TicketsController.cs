using System.Globalization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace TicketTriage.Api
{
    [Route("api/[controller]")]
    [ApiController]
    [Authorize]
    public class TicketsController : ControllerBase
    {
        private readonly AppDbContext _context;
        private readonly GroqService _groq;
        private readonly IEmailService _emailService;
        private readonly ILogger<TicketsController> _logger;

        public TicketsController(AppDbContext context, GroqService groq, IEmailService emailService, ILogger<TicketsController> logger)
        {
            _context = context;
            _groq = groq;
            _emailService = emailService;
            _logger = logger;
        }

        [HttpGet]
        public async Task<IActionResult> GetAllTickets(
            [FromQuery] string? status,
            [FromQuery] string? category,
            [FromQuery] string? priority,
            [FromQuery] string? q = null,
            [FromQuery] int page = 1,
            [FromQuery] int pageSize= 20
        )

        {
            page = Math.Max(1,page);
            pageSize = Math.Clamp(pageSize,1,100);

            var search = q?.Trim();

            if (search?.Length > 200)
            {
                return Problem(
                    statusCode: 400,
                    title: "Search query too long",
                    detail: "Search text must be 200 characters or fewer."
                );
            }


            IQueryable<Ticket> tickets = _context.Tickets.AsNoTracking();
            
            //status filter
            if (!string.IsNullOrEmpty(status))
            {
                if (!Enum.TryParse<TicketStatus>(status, ignoreCase: true, out var statusEnum))
                {
                    return Problem(
                        statusCode: 400,
                        title: "Invalid status value",
                        detail: $"Invalid status. Valid values : {string.Join(", ", Enum.GetNames<TicketStatus>())}"
                    );
                }

                tickets = tickets.Where(t => t.Status == statusEnum);
            }

            if (!string.IsNullOrEmpty(category))
            {
                tickets = tickets.Where(t => t.Category == category);
            }

            if (!string.IsNullOrEmpty(priority))
            {
                tickets = tickets.Where(t => t.Priority == priority);

            }


            //sorting
            // Preserve status/category/priority filters before adding search
            var filteredTickets = tickets;

            var searchMode = "none";
            int totalCount;
            IOrderedQueryable<Ticket> orderedTickets;

            if (search?.StartsWith('#') == true)
            {
                if (!int.TryParse(search.AsSpan(1), NumberStyles.None,
                        CultureInfo.InvariantCulture, out var ticketId) || ticketId <= 0)
                {
                    return Problem(
                        statusCode: 400,
                        title: "Invalid ticket ID search",
                        detail: "Use a positive ticket ID, for example #123."
                    );
                }

                tickets = filteredTickets.Where(t => t.Id == ticketId);
                searchMode = "id";
                totalCount = await tickets.CountAsync();
                orderedTickets = tickets.OrderByDescending(t => t.Id);
            }
            else if (!string.IsNullOrEmpty(search))
            {
                tickets = filteredTickets.Where(t =>
                    t.SearchVector.Matches(
                        EF.Functions.WebSearchToTsQuery("english", search)
                    )
                );

                searchMode = "keyword";
                totalCount = await tickets.CountAsync();

                var terms = search.Split(
                    (char[]?)null,
                    StringSplitOptions.RemoveEmptyEntries
                );

                // Limit fallback to plain words with a meaningful length
                // Preserve special searches such as quoted phrases and OR
                var canUseFuzzy =
                    terms.Any(term => term.Length >= 4) &&
                    terms.All(term => term.All(char.IsLetter)) &&
                    !terms.Any(term =>
                        term.Equals("OR", StringComparison.OrdinalIgnoreCase)
                    );

                if (totalCount == 0 && canUseFuzzy)
                {
                    tickets = filteredTickets.Where(t =>
                        EF.Functions.TrigramsAreWordSimilar(search, t.Subject) ||
                        EF.Functions.TrigramsAreWordSimilar(search, t.Description)
                    );

                    searchMode = "approximate";
                    totalCount = await tickets.CountAsync();

                    orderedTickets = tickets
                        .OrderByDescending(t =>
                            Math.Max(
                                EF.Functions.TrigramsWordSimilarity(
                                    search, t.Subject
                                ),
                                EF.Functions.TrigramsWordSimilarity(
                                    search, t.Description
                                )
                            )
                        )
                        .ThenByDescending(t => t.CreatedAt)
                        .ThenByDescending(t => t.Id);
                }
                else
                {
                    orderedTickets = tickets
                        .OrderByDescending(t =>
                            t.SearchVector.RankCoverDensity(
                                EF.Functions.WebSearchToTsQuery("english", search)
                            )
                        )
                        .ThenByDescending(t => t.CreatedAt)
                        .ThenByDescending(t => t.Id);
                }
            }
            else
            {
                totalCount = await tickets.CountAsync();

                orderedTickets = tickets
                    .OrderByDescending(t => t.CreatedAt)
                    .ThenByDescending(t => t.Id);
            }

            var totalPages = (int)Math.Ceiling(
                totalCount / (double)pageSize
            );

            // Compute in 64 bits so large page numbers cannot overflow
            var offset = ((long)page - 1) * pageSize;
            // An in-range offset is smaller than the int totalCount, so it fits Skip
            var items = offset >= totalCount
                ? new List<Ticket>()
                : await orderedTickets
                    .Skip((int)offset)
                    .Take(pageSize)
                    .ToListAsync();

            var response = new PagedResponse<TicketResponse>
            {
                SearchMode = searchMode,

                Items = items.Select(t => t.ToResponse()).ToList(),
                Page = page,
                PageSize = pageSize,
                TotalCount = totalCount,
                TotalPages = totalPages,
                HasPreviousPage = page > 1,
                HasNextPage = page< totalPages
            };

            return Ok(response);

        }


        [AllowAnonymous]
        [EnableRateLimiting("TicketSubmission")]
        [HttpPost]
        public async Task<IActionResult> CretaeTicket(CreateTicketRequest request)
        {
            var ticket = request.ToEntity();


            _context.Tickets.Add(ticket);
            await _context.SaveChangesAsync();

            var result = await _groq.ClassifyTicketAsync(
                request.Subject,
                request.Description
            );

            if (result is not null)
            {

                ticket.Category = result.Category;
                ticket.Priority = result.Priority;
                ticket.Sentiment = result.Sentiment;
                ticket.AiReasoning = result.Reasoning;
            }
            else
            {
                ticket.Category = "Unclassified";
                ticket.Priority = "Medium";
                ticket.Sentiment = "Unclassified";
                ticket.AiReasoning = "Automatic classification unavailable - please review manually.";
            }

            await _context.SaveChangesAsync();

            _ = Task.Run(async () => // fire and forget
            {
                try
                {
                    await _emailService.SendConfirmationAsync(ticket);
                }
                catch (Exception ex)
                {
                    _logger.LogWarning(ex, "Failed to send confirmation email for ticket #{TicketId}", ticket.Id);
                }
            });

            _logger.LogInformation( "Ticket #{TicketId} created", ticket.Id);

            return CreatedAtAction(
                nameof(GetTicket),
                new { id = ticket.Id },
                ticket.ToResponse()
            );
        }



        [HttpGet("{id}")]
        public async Task<IActionResult> GetTicket(int id)
        {
            var ticket = await _context.Tickets.FindAsync(id);

            if (ticket is null)
            {
                return Problem(statusCode: 404, title: "Ticket not found", detail: $"No ticket found with id {id}");
            }

            return Ok(ticket.ToResponse());
        }




        [HttpPatch("{id}/status")]
        public async Task<IActionResult> UpdateTicketStatus(int id, UpdateTicketStatusRequest request)
        {
            var ticket = await _context.Tickets.FindAsync(id);

            if (ticket is null)
            {
                return Problem(statusCode: 404, title: "Ticket not found", detail: $"No ticket found with id {id}");
            }

            if (!Enum.TryParse<TicketStatus>(request.Status, ignoreCase: true, out var newStatus))
            {
                return Problem(
                    statusCode: 400,
                    title: "Invalid status value",
                    detail: $"Invalid status. Valid values : {string.Join(", ", Enum.GetNames<TicketStatus>())}"
                );
            }

            ticket.Status = newStatus;
            await _context.SaveChangesAsync();

            _ = Task.Run(async () => // fire and forget
           {
               try
               {
                   await _emailService.SendStatusUpdateAsync(ticket);
               }
               catch (Exception ex)
               {
                   _logger.LogWarning(ex, "Failed to send status update email for ticket #{TicketId}", ticket.Id);
               }
           });

            _logger.LogInformation("Ticket #{TicketId} status updated to {Status}", id, newStatus);

            return Ok(ticket.ToResponse());


        }

    }
}
