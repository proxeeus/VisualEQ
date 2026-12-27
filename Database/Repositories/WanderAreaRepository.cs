using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Dapper;
using VisualEQ.Database.Configuration;
using VisualEQ.Database.Constants;
using VisualEQ.Database.Models;
using VisualEQ.Database.Repositories.Base;

namespace VisualEQ.Database.Repositories
{
    public class WanderAreaRepository : RepositoryBase
    {
        public WanderAreaRepository(IDbConnectionFactory connectionFactory) : base(connectionFactory)
        {
        }

        // One for every spawn group of the zone, also for those that don't wander.
        public async Task<List<WanderArea>> GetAreasAsync(string zoneName)
        {
            using (var connection = CreateConnection())
                return (await connection.QueryAsync<WanderArea>(SqlQueries.GetWanderAreas, new { ZoneName = zoneName })).ToList();
        }
    }
}
