using Xunit;

public class FeatureTests
{
    [Fact]
    public void ExtensionIndexerReadsFromEnd()
    {
        Assert.Equal('b', new System.Uri("https://abc/")[^2]);
    }

    [Fact]
    public void StaticInterfaceMethodDoubles()
    {
        Assert.Equal(12, IScale.Twice(6));
    }

    [Fact]
    public void NegativeSkipsRowAndZeroStopsAllRows()
    {
        Assert.Equal(3, new Navigation().CountUntilZero([[1, -1, 2], [3, 4, 0], [5]]));
    }

    [Fact]
    public void ScalarRetainsTheSelectedAlternative()
    {
        Scalar number = 42;
        Scalar text = "forty-two";
        Assert.True(number is int n && n == 42);
        Assert.True(text is string s && s == "forty-two");
    }

    [Fact]
    public void ShapeSwitchIsExhaustive()
    {
        static int Width(Shape shape) => shape switch
        {
            Disk disk => 2 * disk.Radius,
            Square square => square.Side
        };
        Assert.Equal(6, Width(new Disk(3)));
        Assert.Equal(4, Width(new Square(4)));
    }

    [Fact]
    public void CollectionUsesRequestedCapacity()
    {
        var items = new Batch().Start(7);
        Assert.Equal(8, items.Capacity);
        Assert.Equal(7, Assert.Single(items));
    }

    [Fact]
    public void ExplicitLayoutFieldFeedsUnsafeExpression()
    {
        var slot = new Slot { Value = 9 };
        Assert.Equal(10, slot.Next());
    }
}
