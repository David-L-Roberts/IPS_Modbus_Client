using Ips.Modbus.Client.Core.Persistence;
using Ips.Modbus.Client.Persistence;
using Npgsql;
using Xunit;

namespace Ips.Modbus.Client.Persistence.Tests;

public sealed class DbErrorClassifierTests
{
    [Fact]
    public void TransientNpgsqlExceptionClassifiesAsTransient()
    {
        var ex = new NpgsqlException("network drop", new IOException("connection reset"));
        Assert.True(ex.IsTransient);

        var result = DbErrorClassifier.Classify(ex);

        Assert.Equal(DbErrorCategory.Transient, result.Category);
        Assert.False(result.IsResourcePressure);
        Assert.Null(result.SqlState);
    }

    [Fact]
    public void WrappedExceptionsAreUnwrappedForClassification()
    {
        var inner = new PostgresException("terminating", "FATAL", "FATAL", "57P01");
        var aggregate = new AggregateException("wrapped", new InvalidOperationException("outer", inner));

        var result = DbErrorClassifier.Classify(aggregate);

        Assert.Equal(DbErrorCategory.Transient, result.Category);
        Assert.Equal("57P01", result.SqlState);
        Assert.False(result.IsResourcePressure);
    }

    [Theory]
    [InlineData("08000")]
    [InlineData("08006")]
    [InlineData("57P01")]
    [InlineData("57P02")]
    [InlineData("57P03")]
    [InlineData("53000")]
    [InlineData("53300")]
    [InlineData("53400")]
    [InlineData("40001")]
    [InlineData("40P01")]
    [InlineData("55P03")]
    public void TransientSqlStatesClassifyAsTransientWithoutResourcePressure(string sqlState)
    {
        var ex = new PostgresException("transient pg error", "ERROR", "ERROR", sqlState);

        var result = DbErrorClassifier.Classify(ex);

        Assert.Equal(DbErrorCategory.Transient, result.Category);
        Assert.Equal(sqlState, result.SqlState);
        Assert.False(result.IsResourcePressure);
    }

    [Theory]
    [InlineData("53100")]
    [InlineData("53200")]
    public void DiskFullAndOutOfMemoryClassifyAsTransientWithResourcePressure(string sqlState)
    {
        var ex = new PostgresException("resource exhaustion", "ERROR", "ERROR", sqlState);

        var result = DbErrorClassifier.Classify(ex);

        Assert.Equal(DbErrorCategory.Transient, result.Category);
        Assert.Equal(sqlState, result.SqlState);
        Assert.True(result.IsResourcePressure);
    }

    [Theory]
    [InlineData("22001")]
    [InlineData("22P02")]
    [InlineData("23502")]
    [InlineData("23503")]
    [InlineData("23505")]
    [InlineData("23514")]
    public void DataAndConstraintSqlStatesClassifyAsPermanentData(string sqlState)
    {
        var ex = new PostgresException("bad row", "ERROR", "ERROR", sqlState);

        var result = DbErrorClassifier.Classify(ex);

        Assert.Equal(DbErrorCategory.PermanentData, result.Category);
        Assert.Equal(sqlState, result.SqlState);
        Assert.False(result.IsResourcePressure);
    }

    [Theory]
    [InlineData("28000")]
    [InlineData("28P01")]
    [InlineData("3D000")]
    [InlineData("42501")]
    [InlineData("42P01")]
    public void AuthSchemaAndPrivilegeSqlStatesClassifyAsPermanentFatal(string sqlState)
    {
        var ex = new PostgresException("fatal config/auth/schema", "FATAL", "FATAL", sqlState);

        var result = DbErrorClassifier.Classify(ex);

        Assert.Equal(DbErrorCategory.PermanentFatal, result.Category);
        Assert.Equal(sqlState, result.SqlState);
        Assert.False(result.IsResourcePressure);
    }

    [Fact]
    public void NonTransientNpgsqlAndGenericExceptionsClassifyAsPermanentFatal()
    {
        var npgsqlNonTransient = new NpgsqlException("bad protocol state");
        Assert.False(npgsqlNonTransient.IsTransient);
        Assert.Equal(DbErrorCategory.PermanentFatal, DbErrorClassifier.Classify(npgsqlNonTransient).Category);

        var generic = new InvalidOperationException("fatal bug");
        Assert.Equal(DbErrorCategory.PermanentFatal, DbErrorClassifier.Classify(generic).Category);
    }
}
