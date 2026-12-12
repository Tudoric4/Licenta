using System.Reflection;

namespace Licenta.Tests.Integration;

/// <summary>
/// Keeps the tests that start the real Python server from running side by side. These checks
/// read only the attributes, so they run on every machine, with or without <c>LICENTA_TEST_ML</c>.
/// </summary>
public sealed class MlServerCollectionTests
{
    private static readonly Assembly Tests = typeof(MlServerCollectionTests).Assembly;

    [Fact]
    public void Every_class_that_starts_the_real_server_is_in_the_one_collection()
    {
        var classes = Tests.GetTypes()
            .Where(type => type
                .GetMethods(BindingFlags.Instance | BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic)
                .Any(method => method.GetCustomAttributes<MlFactAttribute>().Any()))
            .ToList();

        // The six files Integration/Ml*.cs; fewer means this test no longer finds them.
        Assert.True(classes.Count >= 6, $"Only {classes.Count} classes with an MlFact were found.");

        var outside = classes
            .Where(type => type.GetCustomAttributesData()
                .Where(attribute => attribute.AttributeType == typeof(CollectionAttribute))
                .Select(attribute => attribute.ConstructorArguments[0].Value as string)
                .SingleOrDefault() != MlServerTests.Name)
            .Select(type => type.Name)
            .ToList();

        Assert.Empty(outside);
    }

    [Fact]
    public void The_collection_is_defined_once_and_runs_apart_from_the_parallel_ones()
    {
        var definitions = Tests.GetTypes()
            .SelectMany(type => type.GetCustomAttributesData()
                .Where(attribute => attribute.AttributeType == typeof(CollectionDefinitionAttribute)
                    && attribute.ConstructorArguments.Count == 1
                    && attribute.ConstructorArguments[0].Value as string == MlServerTests.Name)
                .Select(_ => type))
            .ToList();

        Assert.Equal([typeof(MlServerTests)], definitions);
        Assert.True(typeof(MlServerTests).GetCustomAttribute<CollectionDefinitionAttribute>()!.DisableParallelization);
    }

    [Fact]
    public void Nothing_turns_the_assembly_into_one_collection_or_spreads_a_collection_over_threads()
    {
        // Without an assembly-level CollectionBehavior, xUnit keeps its defaults: a class outside
        // any collection is its own collection, collections run in parallel, and the classes and
        // tests of one collection run one after another.
        Assert.Empty(Tests.GetCustomAttributes<CollectionBehaviorAttribute>());
    }
}
