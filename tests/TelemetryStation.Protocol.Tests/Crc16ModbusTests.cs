using System.Text;

namespace TelemetryStation.Protocol.Tests;

public class Crc16ModbusTests
{
    [Fact]
    public void StandardCheckValue()
    {
        // CRC-16/MODBUS 的标准校验值。
        var crc = Crc16Modbus.Compute(Encoding.ASCII.GetBytes("123456789"));
        Assert.Equal(0x4B37, crc);
    }

    [Fact]
    public void KnownModbusRequest()
    {
        // Modbus RTU 读保持寄存器请求 01 03 00 00 00 0A，CRC 按小端写为 C5 CD。
        var crc = Crc16Modbus.Compute([0x01, 0x03, 0x00, 0x00, 0x00, 0x0A]);
        Assert.Equal(0xCDC5, crc);
    }

    [Fact]
    public void EmptyInputReturnsInitialValue()
    {
        Assert.Equal(0xFFFF, Crc16Modbus.Compute([]));
    }
}
