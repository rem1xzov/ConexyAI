using System.Reflection;
using System.Runtime.CompilerServices;
using ConexyAI.Hub;

// SIGNALR_NO_OVERLOADS: SignalR строит диспетчер хаба прямо в MapHub, и перегрузка метода с тем же
// именем роняет старт приложения (проверено: DefaultHubDispatcher..ctor бросает исключение).
// В проде это выглядело как «контейнер backend unhealthy» после деплоя — поэтому проверяем тестом.
internal static class HubContractTests
{
    [ModuleInitializer]
    internal static void Register()
    {
        TestRegistry.Add("hub: method names are unique (SignalR rejects overloads at startup)", UniqueNamesAsync);
        // SIGNALR_LIVE_REVOCATION: у IHubFilter есть default no-op реализации, поэтому фильтр с
        // «почти правильной» сигнатурой компилируется и молча не вызывается. Это уже случалось —
        // проверяем, что ConexyHubFilter переопределяет именно тот член интерфейса, который зовёт SignalR.
        TestRegistry.Add("hub: the revocation filter overrides IHubFilter.InvokeMethodAsync (not a silent no-op)", FilterSignatureAsync);
    }

    private static Task FilterSignatureAsync()
    {
        const string member = nameof(Microsoft.AspNetCore.SignalR.IHubFilter.InvokeMethodAsync);
        var interfaceMethod = typeof(Microsoft.AspNetCore.SignalR.IHubFilter).GetMethod(member)!;
        var implementation = typeof(ConexyHubFilter)
            .GetMethod(member, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);

        TestRegistry.Assert(implementation is not null,
            "ConexyHubFilter must declare InvokeMethodAsync itself; the inherited default is a no-op");
        TestRegistry.Assert(
            implementation!.GetParameters().Select(p => p.ParameterType)
                .SequenceEqual(interfaceMethod.GetParameters().Select(p => p.ParameterType)),
            "ConexyHubFilter.InvokeMethodAsync must take HubInvocationContext and Func<HubInvocationContext, ValueTask<object?>>");
        TestRegistry.Assert(implementation.ReturnType == interfaceMethod.ReturnType,
            "ConexyHubFilter.InvokeMethodAsync must return ValueTask<object?>");
        return Task.CompletedTask;
    }

    private static Task UniqueNamesAsync()
    {
        var names = typeof(ConexyHub)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Where(m => !m.IsSpecialName)
            .Select(m => m.Name)
            .ToList();

        var duplicates = names
            .GroupBy(name => name, StringComparer.Ordinal)
            .Where(group => group.Count() > 1)
            .Select(group => group.Key)
            .ToList();

        TestRegistry.Assert(
            duplicates.Count == 0,
            $"overloaded hub methods break MapHub at startup: {string.Join(", ", duplicates)}");
        return Task.CompletedTask;
    }
}
