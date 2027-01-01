using System.Data;
using System.Reflection;
using Playground.App.Core;
using Playground.App.Services;
using Xunit;

namespace Playground.Tests;

/// <summary>
/// What is declared in front of a captured query to ask SQL Server for its plan. The names and types come from the
/// browser and are written into the text. No server is needed.
/// </summary>
public sealed class SqlServerDeclarationTests
{
    static readonly Func<List<QueryArg>, string> Declarations = typeof(DbService)
        .GetMethod("Declarations", BindingFlags.NonPublic | BindingFlags.Static)!
        .CreateDelegate<Func<List<QueryArg>, string>>();

    static QueryArg Arg(string? name, string? dbType, string? value = "1") => new(name, "Int32", dbType, value);

    static void Refused(string? name, params QueryArg[] args)
    {
        var error = Assert.Throws<ApiException>(() => Declarations([.. args]));

        Assert.Equal(400, error.Status);
        Assert.Equal($"No plan can be asked for with this query's parameter \"{name}\": its name or type is not supported.", error.Message);
    }

    [Fact]
    public void No_parameters_declare_nothing() => Assert.Equal("", Declarations([]));

    [Theory]
    [InlineData(DbType.String, "nvarchar(4000)")]
    [InlineData(DbType.StringFixedLength, "nchar(4000)")]
    [InlineData(DbType.AnsiString, "varchar(8000)")]
    [InlineData(DbType.AnsiStringFixedLength, "char(8000)")]
    [InlineData(DbType.Boolean, "bit")]
    [InlineData(DbType.Byte, "tinyint")]
    [InlineData(DbType.Int16, "smallint")]
    [InlineData(DbType.Int32, "int")]
    [InlineData(DbType.Int64, "bigint")]
    [InlineData(DbType.Single, "real")]
    [InlineData(DbType.Double, "float")]
    [InlineData(DbType.Decimal, "decimal(38, 10)")]
    [InlineData(DbType.Currency, "money")]
    [InlineData(DbType.Date, "date")]
    [InlineData(DbType.Time, "time")]
    [InlineData(DbType.DateTime, "datetime")]
    [InlineData(DbType.DateTime2, "datetime2")]
    [InlineData(DbType.DateTimeOffset, "datetimeoffset")]
    [InlineData(DbType.Guid, "uniqueidentifier")]
    [InlineData(DbType.Xml, "xml")]
    [InlineData(DbType.Binary, "varbinary(max)")]
    public void Each_supported_type_is_declared_as_its_SqlServer_type(DbType dbType, string sqlType) =>
        Assert.Equal($"DECLARE @p {sqlType};\n", Declarations([Arg("@p", dbType.ToString())]));

    [Theory]
    [InlineData("@id", "@id")]
    [InlineData("id", "@id")]
    [InlineData("p0", "@p0")]
    [InlineData("__p_0", "@__p_0")]
    [InlineData("@año_#$", "@año_#$")]
    public void A_name_is_declared_with_one_at_sign(string name, string declared) =>
        Assert.Equal($"DECLARE {declared} int;\n", Declarations([Arg(name, "Int32")]));

    [Fact]
    public void Several_parameters_are_declared_together_in_order_without_their_values() =>
        Assert.Equal("DECLARE @name nvarchar(4000), @id int, @price decimal(38, 10);\n", Declarations(
        [
            Arg("@name", "String", "'; drop table t --"),
            Arg("id", "Int32", null),
            Arg("@price", "Decimal", "1.5"),
        ]));

    [Theory]
    [InlineData(DbType.Object)]
    [InlineData(DbType.SByte)]
    [InlineData(DbType.UInt16)]
    [InlineData(DbType.UInt32)]
    [InlineData(DbType.UInt64)]
    [InlineData(DbType.VarNumeric)]
    public void A_type_with_no_SqlServer_type_is_refused(DbType dbType) => Refused("@p", Arg("@p", dbType.ToString()));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("int32")]
    [InlineData("11")]
    [InlineData("Int32 ")]
    [InlineData("int; drop table t --")]
    public void A_type_that_is_not_listed_is_refused(string? dbType) => Refused("@p", Arg("@p", dbType));

    [Theory]
    [InlineData("")]
    [InlineData("@a b")]
    [InlineData("@id int; drop table t --")]
    [InlineData("@id;drop")]
    [InlineData("@id\n")]
    [InlineData("@id,@other")]
    [InlineData("@id--")]
    [InlineData("@id/*")]
    [InlineData("@id=1")]
    [InlineData("@id'")]
    [InlineData("@[id]")]
    [InlineData("@\"id\"")]
    [InlineData("@a.b")]
    [InlineData("@a(1)")]
    public void A_name_that_could_carry_SQL_is_refused(string name) => Refused(name, Arg(name, "Int32"));

    [Fact]
    public void A_parameter_without_a_name_is_refused() => Refused("", Arg(null, "Int32"));

    [Fact]
    public void One_parameter_that_cannot_be_declared_refuses_them_all() =>
        Refused("@b c", Arg("@a", "Int32"), Arg("@b c", "Int32"), Arg("@d", "Int32"));
}
