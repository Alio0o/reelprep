using ReelPrep.App.Services;

namespace ReelPrep.Tests;

/// <summary>Resizing the results columns works as in Explorer: the dragged edge follows the pointer.</summary>
[Collection("columns")]
public sealed class ColumnTests
{
    private static ResultColumns Fresh(double available)
    {
        var c = ResultColumns.Current;
        c.Reset();
        c.Available = available;
        return c;
    }

    /// <summary>Where each edge is on screen: right of Name, Size, After, Tracks.</summary>
    private static double[] Edges(ResultColumns c)
    {
        double x = 0;
        return [x += c.NameShown, x += c.SizeShown, x += c.AfterShown, x += c.TracksShown];
    }

    [Theory]
    [InlineData("Name", 0)]
    [InlineData("Size", 1)]
    [InlineData("After", 2)]
    [InlineData("Tracks", 3)]
    public void The_dragged_edge_moves_with_the_pointer_and_the_edges_left_of_it_stay(string column, int edge)
    {
        foreach (double dx in new[] { 40.0, -30.0 })
        {
            var c = Fresh(1600);
            var before = Edges(c);
            c.Drag(column, dx);
            var after = Edges(c);
            for (int i = 0; i < 4; i++)
                Assert.Equal(i < edge ? before[i] : before[i] + dx, after[i], 3); // the edge and those right of it move along
        }
    }

    [Fact]
    public void The_last_column_keeps_its_room()
    {
        var c = Fresh(1000);
        c.Drag("Name", 5000);
        Assert.True(Edges(c)[3] <= 1000 - ResultColumns.ActionMin + 0.01);
        c.Drag("Name", -5000);
        Assert.Equal(ResultColumns.NameMinWidth, c.Name);
    }

    [Fact]
    public void A_narrow_window_shrinks_the_columns_together()
    {
        var c = Fresh(500);
        Assert.True(c.Scale < 1);
        Assert.True(Edges(c)[3] <= 500 - ResultColumns.ActionMin + 0.01);
        c.Reset();
        c.Available = 0;
    }
}
