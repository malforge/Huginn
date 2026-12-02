using System.Linq;
using Huginn.Services;
using Xunit;

namespace Huginn.Tests;

public sealed class NaturalComparerTests
{
    [Fact]
    public void Numbers_inside_names_order_by_value()
    {
        string[] sorted = new[] { "v1.10.0", "v1.9.2", "v1.2.0" }.Order(NaturalComparer.Instance).ToArray();

        Assert.Equal(["v1.2.0", "v1.9.2", "v1.10.0"], sorted);
    }

    [Fact]
    public void Timestamped_deploy_tags_order_by_time()
    {
        string newest = new[] { "20261123-1243-214326", "20261201-2010-219330", "20261201-0900-219001" }
            .Max(NaturalComparer.Instance)!;

        Assert.Equal("20261201-2010-219330", newest);
    }
}
