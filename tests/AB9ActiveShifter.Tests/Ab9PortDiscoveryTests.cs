using System;
using System.Collections.Generic;
using AB9ActiveShifter.Core;
using Xunit;

namespace AB9ActiveShifter.Tests
{
    public class Ab9PortDiscoveryTests
    {
        private const string Uevent = "DEVTYPE=usb_interface\nDRIVER=cdc_acm\nPRODUCT=346e/1000/100\n"
            + "TYPE=239/2/1\nINTERFACE=2/2/0\nMODALIAS=usb:v346Ep1000d0100dcEFdsc02dp01ic02isc02ip00in00\n";

        [Theory]
        [InlineData("ttyACM0")]
        [InlineData("ttyACM17")]
        public void ExactAb9CdcMetadataIdentifiesOnlyItsDevicePath(string name)
        {
            string path;
            Assert.True(Ab9PortDiscovery.TryLinuxCdc(name, Uevent, out path));
            Assert.Equal("/dev/" + name, path);
        }

        [Theory]
        [InlineData("PRODUCT=346e/1000/100", "PRODUCT=346e/2/100")] // R9
        [InlineData("PRODUCT=346e/1000/100", "PRODUCT=346e/12/100")] // Connected R9 variant
        [InlineData("PRODUCT=346e/1000/100", "PRODUCT=346e/1002/100")] // AB6
        [InlineData("PRODUCT=346e/1000/100", "PRODUCT=1234/1000/100")]
        [InlineData("PRODUCT=346e/1000/100", "PRODUCT=346e/1000/nope")]
        [InlineData("DRIVER=cdc_acm", "DRIVER=hid-generic")]
        [InlineData("DEVTYPE=usb_interface", "DEVTYPE=usb_device")]
        [InlineData("INTERFACE=2/2/0", "INTERFACE=3/0/0")]
        [InlineData("in00", "in02")]
        [InlineData("v346Ep1000", "v346Ep0002")]
        [InlineData("ic02isc02ip00", "ic03isc00ip00")]
        [InlineData("DRIVER=cdc_acm\n", "")]
        [InlineData("MODALIAS=", "OTHER=")]
        public void OtherModelsInterfacesAndIncompleteMetadataCannotAuthorizeAProbe(string old, string replacement)
        {
            string path;
            Assert.False(Ab9PortDiscovery.TryLinuxCdc("ttyACM0", Uevent.Replace(old, replacement), out path));
            Assert.Null(path);
        }

        [Theory]
        [InlineData("ttyUSB0")]
        [InlineData("ttyACM")]
        [InlineData("../ttyACM0")]
        [InlineData("ttyACM0/../../ttyS0")]
        [InlineData("ttyACM0\n")]
        public void ANameCannotEscapeTheVerifiedCdcDeviceFamily(string name)
        {
            string path;
            Assert.False(Ab9PortDiscovery.TryLinuxCdc(name, Uevent, out path));
        }

        [Fact]
        public void ConflictingDuplicateIdentityFieldsAreRejected()
        {
            string path;
            Assert.False(Ab9PortDiscovery.TryLinuxCdc("ttyACM0", Uevent + "PRODUCT=346e/2/100\n", out path));
        }

        [Theory]
        [InlineData("COM33", true)]
        [InlineData("com7", true)]
        [InlineData("COM65535", true)]
        [InlineData("COM0", false)]
        [InlineData("COM65536", false)]
        [InlineData("COM33\n", false)]
        [InlineData("COM33/../../other", false)]
        public void OnlyRealComNamesCanBeSelected(string name, bool expected)
        {
            Assert.Equal(expected, Ab9PortDiscovery.IsComPort(name));
        }

        [Fact]
        public void WineAliasDiscoveryDoesNotRequireAReportedWindowsPort()
        {
            var aliases = Ab9PortDiscovery.ComAliases(new[] { "c:", "z:", "com33" });
            Assert.Equal(new[] { "COM33" }, aliases);
            Assert.Equal("COM33", Ab9PortDiscovery.SelectMappedPort(new[] { "/dev/ttyACM0" },
                new[] { new KeyValuePair<string, string>(aliases[0], "/dev/ttyACM0") }));
        }

        [Fact]
        public void WineAliasNamesAreValidatedDeduplicatedAndOrderedNumerically()
        {
            Assert.Equal(new[] { "COM9", "COM33", "COM99" }, Ab9PortDiscovery.ComAliases(new[]
            {
                "com99", "COM9", "com33", "COM33", "COM0", "COM65536", "../COM1", "com2\n", "COM3/other"
            }));
        }

        [Fact]
        public void MissingWineAliasesCannotInventAPort()
        {
            Assert.Empty(Ab9PortDiscovery.ComAliases(new[] { "c:", "z:", "com33.invalid" }));
        }

        [Fact]
        public void R9AndStaleComAliasesAreNotSelected()
        {
            var targets = new[]
            {
                new KeyValuePair<string, string>("COM34", "/dev/ttyACM1"),
                new KeyValuePair<string, string>("COM33", "/dev/ttyACM0")
            };
            Assert.Equal("COM33", Ab9PortDiscovery.SelectMappedPort(new[] { "/dev/ttyACM0" }, targets));
            Assert.Null(Ab9PortDiscovery.SelectMappedPort(new[] { "/dev/ttyACM2" }, targets));
            Assert.Null(Ab9PortDiscovery.SelectMappedPort(new string[0], targets));
        }

        [Fact]
        public void UsbRenumberingRequiresAFreshExactMapping()
        {
            var targets = new[] { new KeyValuePair<string, string>("COM40", "/dev/ttyACM2") };
            Assert.Equal("COM40", Ab9PortDiscovery.SelectMappedPort(new[] { "/dev/ttyACM2" }, targets));
            Assert.Null(Ab9PortDiscovery.SelectMappedPort(new[] { "/dev/ttyACM0" }, targets));
        }

        [Fact]
        public void SeveralAliasesOfOneBaseChooseTheLowestLiveComNumber()
        {
            var targets = new[]
            {
                new KeyValuePair<string, string>("COM99", "/dev/ttyACM0"),
                new KeyValuePair<string, string>("COM9", "/dev/ttyACM0")
            };
            Assert.Equal("COM9", Ab9PortDiscovery.SelectMappedPort(new[] { "/dev/ttyACM0", "/dev/ttyACM0" }, targets));
        }

        [Fact]
        public void MultiplePhysicalAb9sAreRefusedEvenIfOnlyOneHasAMapping()
        {
            Assert.Throws<InvalidOperationException>(() => Ab9PortDiscovery.SelectMappedPort(
                new[] { "/dev/ttyACM0", "/dev/ttyACM2" },
                new[] { new KeyValuePair<string, string>("COM33", "/dev/ttyACM0") }));
        }
    }
}
