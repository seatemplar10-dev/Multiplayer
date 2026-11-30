using Multiplayer.API;
using Multiplayer.Client;
using Multiplayer.Common;

namespace Tests;

public class SerializationTest
{
    private static T? RoundtripSerialization<T>(SyncSerialization serialization, T? obj)
    {
        var writer = new ByteWriter();
        serialization.WriteSync(writer, obj);
        return serialization.ReadSync<T>(new ByteReader(writer.ToArray()));
    }

    [Test]
    public void SimpleString()
    {
        var ser = new SyncSerialization(new TestTypeHelper());
        Assert.That(RoundtripSerialization(ser, "abc"), Is.EqualTo("abc"));
    }

    [Test]
    public void LargeStringOver32KiB_RoundTripsAndEnforcesSymmetric256KiBLimit()
    {
        Assert.That(ByteReader.DefaultMaxStringLen, Is.EqualTo(262144));

        // Regression for row 512: 41,836-byte payload previously failed with String too long (41836>32767)
        var row512Sized = new string('a', 41836);
        var w = new ByteWriter();
        w.WriteString(row512Sized);
        Assert.That(new ByteReader(w.ToArray()).ReadString(), Is.EqualTo(row512Sized));

        var lw = new LoggingByteWriter();
        lw.WriteString(row512Sized);
        Assert.That(new LoggingByteReader(lw.ToArray()).ReadStringNullable(), Is.EqualTo(row512Sized));

        var ser = new SyncSerialization(new TestTypeHelper());
        Assert.That(RoundtripSerialization(ser, row512Sized), Is.EqualTo(row512Sized));

        // Exact 262,144 UTF-8 byte boundary succeeds on write and read
        var maxAscii = new string('z', ByteReader.DefaultMaxStringLen);
        var maxWriter = new ByteWriter();
        maxWriter.WriteString(maxAscii);
        Assert.That(new ByteReader(maxWriter.ToArray()).ReadString(), Is.EqualTo(maxAscii));

        // 262,145 UTF-8 bytes fails symmetrically on write (ByteWriter/LoggingByteWriter) and read (ByteReader)
        var overAscii = new string('z', ByteReader.DefaultMaxStringLen + 1);
        Assert.Throws<WriterException>(() => new ByteWriter().WriteString(overAscii));
        Assert.Throws<WriterException>(() => new LoggingByteWriter().WriteString(overAscii));

        // Multi-byte UTF-8: char count < 262,144, UTF-8 byte count == 262,147 > 262,144
        var overMultiByte = new string('€', 87382) + "a"; // 87382 * 3 + 1 = 262,147 UTF-8 bytes
        Assert.Throws<WriterException>(() => new ByteWriter().WriteString(overMultiByte));

        var rawOver = new ByteWriter();
        rawOver.WritePrefixedBytes(System.Text.Encoding.UTF8.GetBytes(overAscii));
        Assert.Throws<ReaderException>(() => new ByteReader(rawOver.ToArray()).ReadString());
        Assert.Throws<ReaderException>(() => new ByteReader(rawOver.ToArray()).ReadStringNullable());
        Assert.Throws<ReaderException>(() => new LoggingByteReader(rawOver.ToArray()).ReadStringNullable());
    }

    [Test]
    public void StringList()
    {
        var ser = new SyncSerialization(new TestTypeHelper());
        List<string> input = ["abc", "def"];
        Assert.That(RoundtripSerialization(ser, input), Is.EqualTo(input));
    }

    [Test]
    public void BasicSyncWorkers()
    {
        var ser = new SyncSerialization(new TestTypeHelper());

        // Construct sync tree
        ser.syncTree = new SyncWorkerDictionaryTree
        {
            {
                (ByteWriter writer, IA a) =>
                {
                    ser.WriteSync(writer, a is A);
                    ser.WriteSyncObject(writer, a, a.GetType());
                },
                reader =>
                {
                    if (ser.ReadSync<bool>(reader))
                        return ser.ReadSync<A>(reader)!;
                    return ser.ReadSync<Z>(reader)!;
                }
            },
            {
                (SyncWorker worker, ref A a) =>
                {
                    worker.Bind(ref a.a);
                }, false, true
            },
            {
                (SyncWorker worker, ref Z z) =>
                {
                    worker.Bind(ref z.z);
                }, false, true
            },
        };

        {
            var input = new A { a = 1 };

            // Sync A as A
            Assert.That(
                RoundtripSerialization(ser, input),
                Is.EqualTo(input)
            );

            // Sync A as IA
            Assert.That(
                RoundtripSerialization<IA>(ser, input),
                Is.EqualTo(input)
            );
        }

        {
            var input = new Z { z = 2 };

            // Sync Z as IA
            Assert.That(
                RoundtripSerialization<IA>(ser, input),
                Is.EqualTo(input)
            );
        }
    }

    [Test]
    public void ImplicitSyncWorker()
    {
        var ser = new SyncSerialization(new TestTypeHelper());

        ser.syncTree = new SyncWorkerDictionaryTree
        {
            {
                (SyncWorker worker, ref C3 c) =>
                {
                    worker.Bind(ref c.b);
                }, true, true
            },
            {
                (SyncWorker worker, ref C2 c) =>
                {
                    worker.Bind(ref c.a);
                }, true, true
            },
            {
                (SyncWorker worker, ref C1 c) =>
                {
                }, true, true
            },
        };

        var input = new C3 { a = 1 };
        Assert.That(
            RoundtripSerialization(ser, input),
            Is.EqualTo(input)
        );
    }

    [Test]
    public void SyncWithImpl()
    {
        var ser = new SyncSerialization(new TestTypeHelper());

        ser.syncTree = new SyncWorkerDictionaryTree
        {
            {
                (SyncWorker worker, ref C2 c) =>
                {
                    worker.Bind(ref c.a);
                }, false, true
            },
            {
                (SyncWorker worker, ref C3 c) =>
                {
                    worker.Bind(ref c.a);
                }, false, true
            },
        };

        ser.RegisterForSyncWithImpl(typeof(C1));

        {
            var input = new C2 { a = 1 };

            Assert.That(
                RoundtripSerialization<C1>(ser, input),
                Is.EqualTo(input)
            );
        }

        {
            var input = new C3 { a = 1 };

            Assert.That(
                RoundtripSerialization<C1>(ser, input),
                Is.EqualTo(input)
            );
        }
    }

    class TestTypeHelper : SyncTypeHelper
    {
        public override List<Type> GetImplementations(Type baseType)
        {
            if (baseType == typeof(C1))
                return [typeof(C2), typeof(C3)];

            return [];
        }
    }

    public class C1;

    public class C2 : C1
    {
        public int a;

        public override bool Equals(object? obj)
        {
            return obj is C2 c && c.a == a;
        }
    }

    public class C3 : C2
    {
        public int b;

        public override bool Equals(object? obj)
        {
            return obj is C3 c && c.b == b && c.a == a;
        }
    }

    public interface IA;

    // Using structs so that equality is by value which simplifies the test code
    public struct A : IA
    {
        public int a;
    }

    public struct Z : IA
    {
        public int z;
    }
}
