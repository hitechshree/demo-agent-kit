using DemoAgent.Shared.Tenancy;

namespace DemoAgent.UnitTests.Data;

public sealed class TenantContextTests
{
    [Fact]
    public void Starts_without_a_tenant()
    {
        Assert.Null(new TenantContext().TenantId);
    }

    [Fact]
    public void Set_once_and_again_with_the_same_tenant()
    {
        var id = Guid.CreateVersion7();
        var context = new TenantContext();
        context.Set(id);
        context.Set(id);
        Assert.Equal(id, context.TenantId);
    }

    [Fact]
    public void Cannot_switch_to_another_tenant()
    {
        var context = new TenantContext();
        context.Set(Guid.CreateVersion7());
        Assert.Throws<InvalidOperationException>(() => context.Set(Guid.CreateVersion7()));
    }

    [Fact]
    public void Empty_tenant_is_rejected()
    {
        Assert.Throws<ArgumentException>(() => new TenantContext().Set(Guid.Empty));
    }
}
