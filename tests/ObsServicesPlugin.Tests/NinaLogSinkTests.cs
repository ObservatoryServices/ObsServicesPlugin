using NUnit.Framework;
using ObsServices.Core.Protocol;
using ObsServicesPlugin.Nina;

namespace ObsServicesPlugin.Tests {

    /// <summary>How log lines are filed under sources; the sink itself needs N.I.N.A.'s logger.</summary>
    public class NinaLogSinkTests {
        [Test]
        public void PluginLinesAreFiledByHowTheyStart() {
            Assert.That(NinaLogSink.PluginSource("agent socket: connected"), Is.EqualTo("plugin.socket"));
            Assert.That(NinaLogSink.PluginSource("upload of abc stalled"), Is.EqualTo("plugin.frames"));
            Assert.That(NinaLogSink.PluginSource("task t1 assigned: M 34"), Is.EqualTo("plugin.tasks"));
            Assert.That(NinaLogSink.PluginSource("update check failed"), Is.EqualTo("plugin.update"));
            Assert.That(NinaLogSink.PluginSource("logs: the service asked to wait"), Is.EqualTo("plugin.logs"));
            Assert.That(NinaLogSink.PluginSource("something else"), Is.EqualTo("plugin"));
        }

        [Test]
        public void NinaLinesAreFiledByTheFileThatWroteThem() {
            Assert.That(NinaLogSink.NinaSource("CameraVM.cs"), Is.EqualTo("nina.camera"));
            Assert.That(NinaLogSink.NinaSource("SequentialContainer.cs"), Is.EqualTo("nina.sequencer"));
            Assert.That(NinaLogSink.NinaSource("TelescopeMediator.cs"), Is.EqualTo("nina.mount"));
            Assert.That(NinaLogSink.NinaSource("AscomDevice.cs"), Is.EqualTo("nina.ascom"));
            Assert.That(NinaLogSink.NinaSource("Something.cs"), Is.EqualTo("nina"));
            Assert.That(NinaLogSink.NinaSource(string.Empty), Is.EqualTo("nina"));
        }

        [Test]
        public void TheLevelSettingReadsLoosely() {
            Assert.That(Plugin.ParseLogLevel("Debug"), Is.EqualTo(LogLevel.Debug));
            Assert.That(Plugin.ParseLogLevel("warning"), Is.EqualTo(LogLevel.Warn));
            Assert.That(Plugin.ParseLogLevel("loud"), Is.EqualTo(LogLevel.Info));
        }
    }
}
