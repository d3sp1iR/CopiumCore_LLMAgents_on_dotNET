using CopiumCore.Infrastructure.Metagraph;
using Xunit;

namespace CopiumCore.Infrastructure.Tests;

public sealed class ProposalImpactTests
{
    [Fact]
    public void GroupCodeChangeAffectsDependency()
    {
        var dependency = new ProposalDependency("doc-1", "groupCode", "\"old\"");
        Assert.True(ProposalImpact.IsAffected(dependency, "doc-1", "groupCode", "\"new\""));
    }

    [Fact]
    public void TitleChangeDoesNotAffectGroupCodeDependency()
    {
        var dependency = new ProposalDependency("doc-1", "groupCode", "\"old\"");
        Assert.False(ProposalImpact.IsAffected(dependency, "doc-1", "title", "\"new title\""));
    }

    [Fact]
    public void RelationActiveChangeUsesExplicitDependencySignature()
    {
        var dependency = new ProposalDependency("link:doc-1:app-1", "active", "true");
        Assert.True(ProposalImpact.IsAffected(dependency, "link:doc-1:app-1", "active", "false"));
    }
}
