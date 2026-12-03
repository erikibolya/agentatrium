#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AgentAtrium.Tests.Web;

/// <summary>
/// Minimal component renderer for interaction tests. HtmlRenderer only returns static markup, so
/// it cannot click a button or observe the re-render after an async action. This renderer exposes
/// the component instance and a small serializer for the render tree it already uses.
/// </summary>
internal sealed class ComponentTestRenderer : Renderer, IAsyncDisposable
{
    private readonly object _gate = new();
    private TaskCompletionSource _nextRender = NewRenderSignal();

    public ComponentTestRenderer(IServiceProvider services)
        : base(services, NullLoggerFactory.Instance)
    {
    }

    public override Dispatcher Dispatcher { get; } = Dispatcher.CreateDefault();

    /// <summary>Completes after the next render batch, once the initial render has settled.</summary>
    public Task NextRenderAsync()
    {
        lock (_gate)
        {
            return _nextRender.Task;
        }
    }

    public async Task<RenderedComponent<T>> RenderAsync<T>(ParameterView parameters)
        where T : IComponent
    {
        T component = default!;
        var componentId = 0;

        await Dispatcher.InvokeAsync(async () =>
        {
            component = (T)InstantiateComponent(typeof(T));
            componentId = AssignRootComponentId(component);
            await RenderRootComponentAsync(componentId, parameters);
        });

        return new RenderedComponent<T>(component, componentId);
    }

    public string GetHtml(int componentId)
    {
        var frames = GetCurrentRenderTreeFrames(componentId);
        var html = new StringBuilder();
        RenderFrames(html, frames.Array, 0, frames.Count);
        return html.ToString();
    }

    protected override void HandleException(Exception exception) => throw exception;

    protected override Task UpdateDisplayAsync(in RenderBatch renderBatch)
    {
        lock (_gate)
        {
            var completed = _nextRender;
            _nextRender = NewRenderSignal();
            completed.TrySetResult();
        }

        return Task.CompletedTask;
    }

    private void RenderFrames(
        StringBuilder html,
        RenderTreeFrame[] frames,
        int start,
        int end)
    {
        var index = start;
        while (index < end)
        {
            ref readonly var frame = ref frames[index];
            switch (frame.FrameType)
            {
                case RenderTreeFrameType.Element:
                    RenderElement(html, frames, index, end);
                    index += frame.ElementSubtreeLength;
                    break;

                case RenderTreeFrameType.Text:
                    html.Append(frame.TextContent);
                    index++;
                    break;

                case RenderTreeFrameType.Markup:
                    html.Append(frame.MarkupContent);
                    index++;
                    break;

                case RenderTreeFrameType.Region:
                    RenderFrames(html, frames, index + 1, index + frame.RegionSubtreeLength);
                    index += frame.RegionSubtreeLength;
                    break;

                case RenderTreeFrameType.Component:
                    // Child components keep their frames in their own tree; render that subtree so
                    // assertions see the same rows the browser would (goal rows, task rows, office).
                    var childFrames = GetCurrentRenderTreeFrames(frame.ComponentId);
                    RenderFrames(html, childFrames.Array, 0, childFrames.Count);
                    index += frame.ComponentSubtreeLength;
                    break;

                default:
                    index++;
                    break;
            }
        }
    }

    private void RenderElement(
        StringBuilder html,
        RenderTreeFrame[] frames,
        int index,
        int end)
    {
        ref readonly var element = ref frames[index];
        var attributesEnd = index + 1;
        while (attributesEnd < end
            && frames[attributesEnd].FrameType == RenderTreeFrameType.Attribute)
        {
            attributesEnd++;
        }

        html.Append('<').Append(element.ElementName);

        for (var attributeIndex = index + 1; attributeIndex < attributesEnd; attributeIndex++)
        {
            ref readonly var attribute = ref frames[attributeIndex];
            if (attribute.AttributeName.StartsWith("on", StringComparison.Ordinal))
            {
                continue;
            }

            var value = attribute.AttributeValue;
            if (value is EventCallback or MulticastDelegate || value is null)
            {
                continue;
            }

            if (value is bool flag)
            {
                if (flag)
                {
                    html.Append(' ').Append(attribute.AttributeName);
                }

                continue;
            }

            html.Append(' ')
                .Append(attribute.AttributeName)
                .Append("=\"")
                .Append(value)
                .Append('"');
        }

        html.Append('>');
        RenderFrames(html, frames, attributesEnd, index + element.ElementSubtreeLength);
        html.Append("</").Append(element.ElementName).Append('>');
    }

    private static TaskCompletionSource NewRenderSignal() =>
        new(TaskCreationOptions.RunContinuationsAsynchronously);
}

internal sealed record RenderedComponent<T>(T Component, int ComponentId) where T : IComponent;
