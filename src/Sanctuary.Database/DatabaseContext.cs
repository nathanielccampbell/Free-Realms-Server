using Microsoft.EntityFrameworkCore;

using Sanctuary.Database.Entities;

namespace Sanctuary.Database;

public abstract class DatabaseContext : DbContext
{
    public DbSet<DbUser> Users => Set<DbUser>();
    public DbSet<DbDeviceToken> DeviceTokens => Set<DbDeviceToken>();
    public DbSet<DbItem> Items => Set<DbItem>();
    public DbSet<DbTitle> Titles => Set<DbTitle>();
    public DbSet<DbMount> Mounts => Set<DbMount>();
    public DbSet<DbPet> Pets => Set<DbPet>();
    public DbSet<DbGuild> Guilds => Set<DbGuild>();
    public DbSet<DbHouse> Houses => Set<DbHouse>();
    public DbSet<DbHouseFixture> HouseFixtures => Set<DbHouseFixture>();
    public DbSet<DbHouseVote> HouseVotes => Set<DbHouseVote>();
    public DbSet<DbPlotVote> PlotVotes => Set<DbPlotVote>();
    public DbSet<DbFriend> Friends => Set<DbFriend>();
    public DbSet<DbIgnore> Ignores => Set<DbIgnore>();
    public DbSet<DbProfile> Profiles => Set<DbProfile>();
    public DbSet<DbCharacter> Characters => Set<DbCharacter>();
    public DbSet<DbGuildMember> GuildMembers => Set<DbGuildMember>();
    public DbSet<DbCharacterQuest> CharacterQuests => Set<DbCharacterQuest>();
    public DbSet<DbCharacterCollectionEntry> CharacterCollectionEntries => Set<DbCharacterCollectionEntry>();
    public DbSet<DbCharacterCompletedCollection> CharacterCompletedCollections => Set<DbCharacterCompletedCollection>();
    public DbSet<DbCharacterQuestProgress> CharacterQuestProgress => Set<DbCharacterQuestProgress>();

    public DatabaseContext()
    {
    }

    public DatabaseContext(DbContextOptions options) : base(options)
    {
    }
}
