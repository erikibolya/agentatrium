#pragma warning disable BL0006 // Test-only renderer walks the render tree directly.
using System.Reflection;
using System.Text;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.RenderTree;
using Microsoft.AspNetCore.Components.Web;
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
    private readonly Dictionary<int, ParameterView> _rootParameters = [];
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
            _rootParameters[componentId] = parameters;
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

    /// <summary>
    /// Invokes the handler the browser would invoke on the rendered element that carries
    /// <paramref name="matchAttribute"/>="<paramref name="matchValue"/>". Dispatching the real
    /// <see cref="EventCallback"/> means a missing or wrong binding fails the test instead of
    /// being bypassed by a direct component-method call.
    /// </summary>
    public async Task DispatchEventAsync(
        int componentId,
        string matchAttribute,
        string matchValue,
        string eventAttributeName,
        EventArgs eventArgs)
    {
        await Dispatcher.InvokeAsync(async () =>
        {
            var match = FindEventHandler(
                    componentId,
                    matchAttribute,
                    matchValue,
                    eventAttributeName)
                ?? throw new InvalidOperationException(
                    $"No rendered element has {matchAttribute}=\"{matchValue}\" with an {eventAttributeName} handler.");
            await InvokeHandlerAsync(match.Handler, eventArgs);

            // A Razor handler may reach the render tree as a plain delegate (Func<Task>) instead
            // of an EventCallback. The browser's renderer re-renders the owning component after
            // every event, so mirror that step or the changed state would stay invisible.
            RequestRender(match.Owner);
        });
    }

    private EventHandlerMatch? FindEventHandler(
        int componentId,
        string matchAttribute,
        string matchValue,
        string eventAttributeName)
    {
        var frames = GetCurrentRenderTreeFrames(componentId);
        return FindEventHandler(
            frames.Array,
            0,
            frames.Count,
            GetComponentState(componentId).Component,
            matchAttribute,
            matchValue,
            eventAttributeName);
    }

    private EventHandlerMatch? FindEventHandler(
        RenderTreeFrame[] frames,
        int start,
        int end,
        IComponent owner,
        string matchAttribute,
        string matchValue,
        string eventAttributeName)
    {
        var index = start;
        while (index < end)
        {
            ref readonly var frame = ref frames[index];
            switch (frame.FrameType)
            {
                case RenderTreeFrameType.Element:
                    var attributesEnd = index + 1;
                    while (attributesEnd < end
                        && frames[attributesEnd].FrameType == RenderTreeFrameType.Attribute)
                    {
                        attributesEnd++;
                    }

                    var matches = false;
                    object? handler = null;
                    for (var attributeIndex = index + 1; attributeIndex < attributesEnd; attributeIndex++)
                    {
                        ref readonly var attribute = ref frames[attributeIndex];
                        if (attribute.AttributeName == matchAttribute
                            && string.Equals(attribute.AttributeValue?.ToString(), matchValue, StringComparison.Ordinal))
                        {
                            matches = true;
                        }

                        if (attribute.AttributeName == eventAttributeName)
                        {
                            handler = attribute.AttributeValue;
                        }
                    }

                    if (matches && handler is not null)
                    {
                        return new EventHandlerMatch(handler, owner);
                    }

                    var nested = FindEventHandler(
                        frames,
                        attributesEnd,
                        index + frame.ElementSubtreeLength,
                        owner,
                        matchAttribute,
                        matchValue,
                        eventAttributeName);
                    if (nested is not null)
                    {
                        return nested;
                    }

                    index += frame.ElementSubtreeLength;
                    break;

                case RenderTreeFrameType.Component:
                    var childOwner = GetComponentState(frame.ComponentId).Component;
                    var childFrames = GetCurrentRenderTreeFrames(frame.ComponentId);
                    nested = FindEventHandler(
                        childFrames.Array,
                        0,
                        childFrames.Count,
                        childOwner,
                        matchAttribute,
                        matchValue,
                        eventAttributeName);
                    if (nested is not null)
                    {
                        return nested;
                    }

                    index += frame.ComponentSubtreeLength;
                    break;

                case RenderTreeFrameType.Region:
                    nested = FindEventHandler(
                        frames,
                        index + 1,
                        index + frame.RegionSubtreeLength,
                        owner,
                        matchAttribute,
                        matchValue,
                        eventAttributeName);
                    if (nested is not null)
                    {
                        return nested;
                    }

                    index += frame.RegionSubtreeLength;
                    break;

                default:
                    index++;
                    break;
            }
        }

        return null;
    }

    private static void RequestRender(IComponent owner)
    {
        var stateHasChanged = owner.GetType().GetMethod(
            "StateHasChanged",
            BindingFlags.Instance | BindingFlags.NonPublic);
        stateHasChanged?.Invoke(owner, null);
    }

    private sealed record EventHandlerMatch(object Handler, IComponent Owner);

    private static async Task InvokeHandlerAsync(object handler, EventArgs eventArgs)
    {
        if (handler is EventCallback callback)
        {
            await callback.InvokeAsync(eventArgs);
            return;
        }

        if (handler is not Delegate && handler.GetType().GetMethod(
                "InvokeAsync",
                BindingFlags.Public | BindingFlags.Instance,
                binder: null,
                types: new[] { typeof(object) },
                modifiers: null) is { } objectInvoke)
        {
            // An EventCallback<T> can expose a single-argument InvokeAsync; call it with the
            // concrete ChangeEventArgs/MouseEventArgs the binding expects.
            await AwaitResultAsync(objectInvoke.Invoke(handler, new object?[] { eventArgs }));
            return;
        }

        if (handler is Delegate del)
        {
            var result = del.Method.GetParameters().Length == 0
                ? del.DynamicInvoke()
                : del.DynamicInvoke(eventArgs);
            await AwaitResultAsync(result);
            return;
        }

        var invoke = handler.GetType()
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .FirstOrDefault(method => method.Name == "InvokeAsync"
                && method.GetParameters().Length == 1
                && method.GetParameters()[0].ParameterType.IsInstanceOfType(eventArgs))
            ?? throw new InvalidOperationException(
                $"The {handler.GetType().FullName} handler cannot accept {eventArgs.GetType().Name}.");
        await AwaitResultAsync(invoke.Invoke(handler, new object?[] { eventArgs }));
    }

    private static async Task AwaitResultAsync(object? result)
    {
        if (result is Task task)
        {
            await task;
        }
    }

    /// <summary>
    /// Returns the live child component instances of <paramref name="componentId"/>. The HTML
    /// serializer deliberately skips child component frames, so an interaction test that must
    /// click a child's handler (for example the desk's back button) reaches the instance here.
    /// </summary>
    public IReadOnlyList<T> FindComponents<T>(int componentId)
        where T : IComponent
    {
        var frames = GetCurrentRenderTreeFrames(componentId);
        var found = new List<T>();
        FindComponents(frames.Array, 0, frames.Count, found);
        return found;
    }

    private static void FindComponents<T>(
        RenderTreeFrame[] frames,
        int start,
        int end,
        List<T> found)
        where T : IComponent
    {
        var index = start;
        while (index < end)
        {
            ref readonly var frame = ref frames[index];
            switch (frame.FrameType)
            {
                case RenderTreeFrameType.Element:
                case RenderTreeFrameType.Region:
                    var subtreeLength = frame.FrameType == RenderTreeFrameType.Element
                        ? frame.ElementSubtreeLength
                        : frame.RegionSubtreeLength;
                    var subtreeEnd = index + subtreeLength;

                    // Element attributes sit between the element and its child frames; walking
                    // them is harmless because an attribute frame is skipped by the default arm.
                    FindComponents(frames, index + 1, subtreeEnd, found);
                    index = subtreeEnd;
                    break;

                case RenderTreeFrameType.Component:
                    if (frame.Component is T component)
                    {
                        found.Add(component);
                    }

                    FindComponents(frames, index + 1, index + frame.ComponentSubtreeLength, found);
                    index += frame.ComponentSubtreeLength;
                    break;

                default:
                    index++;
                    break;
            }
        }
    }

    /// <summary>
    /// Clicks the element carrying <c>data-testid</c> by invoking its real <c>onclick</c>
    /// callback. Call inside <see cref="Dispatcher"/> so the component can render in response.
    /// </summary>
    public async Task ClickAsync(int componentId, string testId, MouseEventArgs? args = null)
    {
        var callback = FindEventHandler(
            GetCurrentRenderTreeFrames(componentId).Array,
            0,
            GetCurrentRenderTreeFrames(componentId).Count,
            testId,
            "onclick");

        if (callback is null)
        {
            throw new InvalidOperationException(
                $"No clickable element with data-testid=\"{testId}\" was rendered.");
        }

        switch (callback)
        {
            case EventCallback eventCallback:
                await eventCallback.InvokeAsync(args ?? new MouseEventArgs());
                break;
            case MulticastDelegate handler:
                var handlerParameters = handler.Method.GetParameters();
                var result = handlerParameters.Length == 0
                    ? handler.DynamicInvoke()
                    : handler.DynamicInvoke(args ?? new MouseEventArgs());
                if (result is Task task)
                {
                    await task;
                }

                break;
            default:
                throw new InvalidOperationException(
                    $"The onclick handler on data-testid=\"{testId}\" is not callable.");
        }

        // A raw delegate handler (a void method group) does not go through ComponentBase's
        // event pipeline, so re-apply the root parameters to render the state it changed.
        if (_rootParameters.TryGetValue(componentId, out var parameters))
        {
            await RenderRootComponentAsync(componentId, parameters);
        }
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

    private object? FindEventHandler(
        RenderTreeFrame[] frames,
        int start,
        int end,
        string testId,
        string attributeName)
    {
        var index = start;
        while (index < end)
        {
            ref readonly var frame = ref frames[index];
            switch (frame.FrameType)
            {
                case RenderTreeFrameType.Element:
                {
                    var attributesEnd = index + 1;
                    var matched = false;
                    object? handler = null;
                    while (attributesEnd < end
                        && frames[attributesEnd].FrameType == RenderTreeFrameType.Attribute)
                    {
                        ref readonly var attribute = ref frames[attributesEnd];
                        if (attribute.AttributeName == "data-testid"
                            && string.Equals(
                                attribute.AttributeValue?.ToString(),
                                testId,
                                StringComparison.Ordinal))
                        {
                            matched = true;
                        }

                        if (attribute.AttributeName == attributeName)
                        {
                            handler = attribute.AttributeValue;
                        }

                        attributesEnd++;
                    }

                    if (matched && handler is not null)
                    {
                        return handler;
                    }

                    var nested = FindEventHandler(
                        frames,
                        attributesEnd,
                        index + frame.ElementSubtreeLength,
                        testId,
                        attributeName);
                    if (nested is not null)
                    {
                        return nested;
                    }

                    index += frame.ElementSubtreeLength;
                    break;
                }

                case RenderTreeFrameType.Component:
                {
                    var childFrames = GetCurrentRenderTreeFrames(frame.ComponentId);
                    var nested = FindEventHandler(
                        childFrames.Array,
                        0,
                        childFrames.Count,
                        testId,
                        attributeName);
                    if (nested is not null)
                    {
                        return nested;
                    }

                    index += frame.ComponentSubtreeLength;
                    break;
                }

                case RenderTreeFrameType.Region:
                {
                    var nested = FindEventHandler(
                        frames,
                        index + 1,
                        index + frame.RegionSubtreeLength,
                        testId,
                        attributeName);
                    if (nested is not null)
                    {
                        return nested;
                    }

                    index += frame.RegionSubtreeLength;
                    break;
                }

                default:
                    index++;
                    break;
            }
        }

        return null;
    }

    private void RenderFrames(
        StringBuilder html,
        RenderTreeFrame[] frames,
        int start,
        int end)
    {        var index = start;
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
