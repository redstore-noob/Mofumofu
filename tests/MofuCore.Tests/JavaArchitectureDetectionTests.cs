using MofuCore.Java;
using Xunit;

namespace MofuCore.Tests;

public sealed class JavaArchitectureDetectionTests
{
    [Fact]
    public void Legacy_client_banner_without_bitness_stays_unknown_until_properties_are_available()
    {
        const string banner = "java version \"1.8.0_402\"\nJava(TM) SE Runtime Environment (build 1.8.0_402-b06)\nJava HotSpot(TM) Client VM (build 25.402-b06, mixed mode)";
        Assert.Equal(string.Empty, JavaPathSearch.DetectArchitecture(banner));
        Assert.Equal("x86", JavaPathSearch.DetectArchitecture(banner + "\n    sun.arch.data.model = 32\n"));
    }

    [Fact]
    public void Jvm_properties_distinguish_32_and_64_bit_data_models()
    {
        Assert.Equal("x86", JavaPathSearch.DetectArchitecture("sun.arch.data.model = 32"));
        Assert.Equal("x64", JavaPathSearch.DetectArchitecture("sun.arch.data.model = 64"));
        Assert.Equal("aarch64", JavaPathSearch.DetectArchitecture("os.arch = aarch64\nsun.arch.data.model = 64"));
    }

    [Fact]
    public void Unrelated_or_truncated_numbers_do_not_forge_a_32_bit_result()
    {
        Assert.Equal(string.Empty, JavaPathSearch.DetectArchitecture("some.other.property = 32"));
        Assert.Equal(string.Empty, JavaPathSearch.DetectArchitecture("sun.arch.data.model = 320"));
    }
}
