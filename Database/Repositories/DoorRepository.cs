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
    public class DoorRepository : RepositoryBase
    {
        public DoorRepository(IDbConnectionFactory connectionFactory) : base(connectionFactory)
        {
        }

        public async Task<List<Door>> GetDoorsAsync(string zoneName)
        {
            using (var connection = CreateConnection())
                return (await connection.QueryAsync<Door>(SqlQueries.GetDoors, new { ZoneName = zoneName })).ToList();
        }

        // The names of the keys.
        public async Task<List<ReferenceItem>> GetItemNamesAsync(ICollection<int> ids)
        {
            if (ids.Count == 0) return new List<ReferenceItem>();
            using (var connection = CreateConnection())
                return (await connection.QueryAsync<ReferenceItem>(SqlQueries.GetItemNames, new { Ids = ids })).ToList();
        }
    }
}
