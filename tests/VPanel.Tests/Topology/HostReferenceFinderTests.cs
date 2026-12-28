using VPanel.Infrastructure.Topology;

namespace VPanel.Tests.Topology;

public class HostReferenceFinderTests
{
    [Theory]
    [InlineData("DATABASE_URL", "postgres://app:s3cret@postgres:5432/db?sslmode=disable", "postgres")]
    [InlineData("SPRING_DATASOURCE", "jdbc:postgresql://db:5432/app", "db")]
    [InlineData("SQLALCHEMY", "postgresql+asyncpg://u:p@db/app", "db")]
    [InlineData("KAFKA", "PLAINTEXT://k1:9092,k2:9092", "k1,k2")]
    [InlineData("ConnectionStrings__Default", "Host=postgres;Port=5432;Username=app;Password=x", "postgres")]
    [InlineData("ConnectionStrings__Redis", "redis", "redis")]
    [InlineData("MSSQL", "Server=tcp:sql,1433;User Id=sa", "sql")]
    [InlineData("LIBPQ", "user=app host=pg dbname=x", "pg")]
    [InlineData("GO_DSN", "user:pass@tcp(mysql:3306)/app", "mysql")]
    [InlineData("REDIS", "redis:6379,password=x", "redis")]
    [InlineData("PGHOST", "postgres", "postgres")]
    [InlineData("redis__host", "redis", "redis")]
    [InlineData("REDIS_HOST_1", "redis-1", "redis-1")]
    public void Finds_hosts(string key, string value, string expected) =>
        Assert.Equal(expected.Split(','), HostReferenceFinder.InVariable(key, value).Order());

    [Theory]
    [InlineData("DB_USER", "postgres")]
    [InlineData("POSTGRES_DB", "postgres")]
    [InlineData("SERVER_USER", "postgres")]
    [InlineData("SECURITY", "postgres")]
    [InlineData("POSTGRES_IMAGE", "postgres:18")]
    [InlineData("REGISTRY", "ghcr.io/acme/postgres:18")]
    [InlineData("CREDENTIALS", "postgres:12345@")]
    [InlineData("DATABASE_URL", "")]
    public void Ignores_users_names_and_images(string key, string value) =>
        Assert.Empty(HostReferenceFinder.InVariable(key, value));

    [Fact]
    public void User_and_password_of_a_url_are_not_hosts() =>
        Assert.Equal(["db"], HostReferenceFinder.InVariable("URL", "postgres://postgres:12345@db/postgres"));

    [Fact]
    public void Command_only_matches_addresses()
    {
        Assert.Equal(["postgres"], HostReferenceFinder.InText("wait-for postgres:5432 -- run"));
        Assert.Empty(HostReferenceFinder.InText("psql -U postgres postgres"));
    }
}
