using CreatorFlow.Core.Canvas;

namespace CreatorFlow.Test;

public class CanvasSignatureTests
{
    private static CanvasDocument SampleDoc()
    {
        var doc = new CanvasDocument();
        var a = new CanvasNode { Id = "a", Type = CanvasNodeType.Text, X = 1, Y = 2 };
        a.Data.TextContent = "cảnh 1";
        var b = new CanvasNode { Id = "b", Type = CanvasNodeType.Image, X = 3, Y = 4 };
        b.Data.AssetPath = "assets/x.png";
        doc.Nodes.AddRange([a, b]);
        doc.Edges.Add(new CanvasEdge { Id = "e1", Source = "a", Target = "b" });
        return doc;
    }

    [Fact]
    public void SameContent_SameSignature()
    {
        Assert.Equal(CanvasSignature.Compute(SampleDoc()), CanvasSignature.Compute(SampleDoc()));
    }

    [Fact]
    public void ContentEdit_ChangesSignature()
    {
        var doc = SampleDoc();
        var before = CanvasSignature.Compute(doc);
        doc.Nodes[0].Data.TextContent = "nội dung mới";

        Assert.NotEqual(before, CanvasSignature.Compute(doc));
    }

    [Fact]
    public void GenerationPromptEdit_ChangesSignature()
    {
        var doc = SampleDoc();
        doc.Nodes[0].Data.Prompt = "prompt cũ";
        var before = CanvasSignature.Compute(doc);
        doc.Nodes[0].Data.Prompt = "prompt mới";

        Assert.NotEqual(before, CanvasSignature.Compute(doc));
    }

    [Fact]
    public void PositionEdit_ChangesSignature()
    {
        var doc = SampleDoc();
        var before = CanvasSignature.Compute(doc);
        doc.Nodes[0].X = 999;

        Assert.NotEqual(before, CanvasSignature.Compute(doc));
    }

    [Fact]
    public void EdgeEdit_ChangesSignature()
    {
        var doc = SampleDoc();
        var before = CanvasSignature.Compute(doc);
        doc.Edges.Add(new CanvasEdge { Id = "e2", Source = "b", Target = "a" });

        Assert.NotEqual(before, CanvasSignature.Compute(doc));
    }

    private static CanvasDocument SampleShotDoc()
    {
        var doc = SampleDoc();
        doc.Nodes.Add(new CanvasNode
        {
            Id = "shot",
            Type = CanvasNodeType.Shot,
            Data = new CanvasNodeData
            {
                ShotTitle = "Bình minh",
                DurationSeconds = 4.5,
                ShotOrder = 0,
            },
        });
        return doc;
    }

    [Fact]
    public void ShotTitleEdit_ChangesSignature()
    {
        var doc = SampleShotDoc();
        var before = CanvasSignature.Compute(doc);
        doc.Nodes.Single(node => node.Id == "shot").Data.ShotTitle = "Hoàng hôn";

        Assert.NotEqual(before, CanvasSignature.Compute(doc));
    }

    [Fact]
    public void ShotDurationEdit_ChangesSignature()
    {
        var doc = SampleShotDoc();
        var before = CanvasSignature.Compute(doc);
        doc.Nodes.Single(node => node.Id == "shot").Data.DurationSeconds = 6;

        Assert.NotEqual(before, CanvasSignature.Compute(doc));
    }

    [Fact]
    public void ShotOrderEdit_ChangesSignature()
    {
        var doc = SampleShotDoc();
        var before = CanvasSignature.Compute(doc);
        doc.Nodes.Single(node => node.Id == "shot").Data.ShotOrder = 1;

        Assert.NotEqual(before, CanvasSignature.Compute(doc));
    }

    [Fact]
    public void NodesOnly_IgnoresEdges()
    {
        var doc = SampleDoc();
        var before = CanvasSignature.Compute(doc.Nodes);
        doc.Edges.Add(new CanvasEdge { Id = "e2", Source = "b", Target = "a" });

        Assert.Equal(before, CanvasSignature.Compute(doc.Nodes));
    }
}
