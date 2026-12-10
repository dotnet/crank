// Licensed to the .NET Foundation under one or more agreements.
// The .NET Foundation licenses this file to you under the MIT license.
// See the LICENSE file in the project root for more information.

using System;
using System.Globalization;
using Microsoft.Crank.Agent;
using Microsoft.Crank.Models;
using Xunit;

namespace Microsoft.Crank.UnitTests
{
    public class DockerStatsTests
    {
        [Theory]
        [InlineData("0B", 0L)]
        [InlineData("123B", 123L)]
        [InlineData("968KiB", 991232L)]
        [InlineData("1.5KiB", 1536L)]
        [InlineData("1.5MiB", 1572864L)]
        [InlineData("1.5GiB", 1610612736L)]
        [InlineData("1TiB", 1099511627776L)]
        [InlineData("1PiB", 1125899906842624L)]
        [InlineData("1EiB", 1152921504606846976L)]
        [InlineData("1.5kB", 1500L)]
        [InlineData("1.5KB", 1500L)]
        [InlineData("1.5MB", 1500000L)]
        [InlineData("1.5GB", 1500000000L)]
        [InlineData("1TB", 1000000000000L)]
        [InlineData("1PB", 1000000000000000L)]
        [InlineData("1EB", 1000000000000000000L)]
        [InlineData("  1.5 KiB \r\n", 1536L)]
        [InlineData("9223372036854775807B", long.MaxValue)]
        public void TryParseDockerMemory_ConvertsToBytes(string value, long expected)
        {
            Assert.True(Startup.TryParseDockerMemory(value, out var bytes));
            Assert.Equal(expected, bytes);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData(" ")]
        [InlineData("968")]
        [InlineData("968Ki")]
        [InlineData("1XB")]
        [InlineData("KiB")]
        [InlineData("invalidMiB")]
        [InlineData("-1KiB")]
        [InlineData("NaNMiB")]
        [InlineData("InfinityB")]
        [InlineData("1,5MiB")]
        [InlineData("9223372036854775808B")]
        [InlineData("8EiB")]
        [InlineData("79228162514264337593543950335GiB")]
        [InlineData("999999999999999999999999999999999999B")]
        public void TryParseDockerMemory_InvalidValue_ReturnsFalse(string value)
        {
            Assert.False(Startup.TryParseDockerMemory(value, out var bytes));
            Assert.Equal(0L, bytes);
        }

        [Theory]
        [InlineData("2.0%-968KiB / 128MiB", 1, 2d, 2d, 1d)]
        [InlineData("15.4%-1.5GiB / 2GiB", 4, 4d, 15d, 1536d)]
        [InlineData("15.4%-1.5MiB / 128MiB", 1, 15d, 15d, 2d)]
        [InlineData("0.0%-0B / 128MiB", 1, 0d, 0d, 0d)]
        [InlineData("2.0%-1000001B / 128MiB", 1, 2d, 2d, 1d)]
        public void RecordDockerStats_RecordsCpuAndWorkingSet(string stats, int cpuCount, double cpu, double rawCpu, double memory)
        {
            var job = new Job();
            var timestamp = DateTime.UtcNow;

            Startup.RecordDockerStats(job, stats, timestamp, cpuCount);

            Assert.Equal(3, job.Measurements.Count);
            AssertMeasurement(job, Measurements.BenchmarksCpu, cpu, timestamp);
            AssertMeasurement(job, Measurements.BenchmarksCpuRaw, rawCpu, timestamp);
            AssertMeasurement(job, Measurements.BenchmarksWorkingSet, memory, timestamp);
        }

        [Theory]
        [InlineData("15.4%-invalid / 128MiB")]
        [InlineData("15.4%-968Ki / 128MiB")]
        [InlineData("15.4%--1MiB / 128MiB")]
        [InlineData("15.4%-8EiB / 128MiB")]
        [InlineData("15.4%-")]
        [InlineData("15.4%")]
        public void RecordDockerStats_InvalidMemory_PreservesCpu(string stats)
        {
            var job = new Job();
            var timestamp = DateTime.UtcNow;

            Startup.RecordDockerStats(job, stats, timestamp, 4);

            Assert.Equal(2, job.Measurements.Count);
            AssertMeasurement(job, Measurements.BenchmarksCpu, 4d, timestamp);
            AssertMeasurement(job, Measurements.BenchmarksCpuRaw, 15d, timestamp);
        }

        [Theory]
        [InlineData("invalid%-968KiB / 128MiB")]
        [InlineData("NaN%-968KiB / 128MiB")]
        [InlineData("Infinity%-968KiB / 128MiB")]
        public void RecordDockerStats_InvalidCpu_RecordsOnlyMemory(string stats)
        {
            var job = new Job();
            var timestamp = DateTime.UtcNow;

            Startup.RecordDockerStats(job, stats, timestamp, 1);

            Assert.Single(job.Measurements);
            AssertMeasurement(job, Measurements.BenchmarksWorkingSet, 1d, timestamp);
        }

        [Fact]
        public void RecordDockerStats_UsesInvariantCulture()
        {
            var previousCulture = CultureInfo.CurrentCulture;

            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("fr-FR");
                var job = new Job();
                var timestamp = DateTime.UtcNow;

                Assert.True(Startup.TryParseDockerMemory("1.5KiB", out var bytes));
                Assert.Equal(1536L, bytes);
                Startup.RecordDockerStats(job, "2.5%-1.5MiB / 128MiB", timestamp, 1);

                Assert.Equal(3, job.Measurements.Count);
                AssertMeasurement(job, Measurements.BenchmarksCpu, 2d, timestamp);
                AssertMeasurement(job, Measurements.BenchmarksCpuRaw, 2d, timestamp);
                AssertMeasurement(job, Measurements.BenchmarksWorkingSet, 2d, timestamp);
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
            }
        }

        private static void AssertMeasurement(Job job, string name, double value, DateTime timestamp)
        {
            var measurement = Assert.Single(job.Measurements, measurement => measurement.Name == name);
            Assert.Equal(value, Assert.IsType<double>(measurement.Value));
            Assert.Equal(timestamp, measurement.Timestamp);
        }
    }
}
