using MongoDB.Bson;
using MongoDB.Driver;

namespace Cynthia.Card.Server
{
    public partial class GwentDatabaseService
    {
        internal IMongoCollection<BsonDocument> AisMatches => GetDatabase().GetCollection<BsonDocument>("ais_matches");
        internal IMongoCollection<GameResult> AisLegacyResults => GetDatabase().GetCollection<GameResult>("aigameresults");
    }
}
