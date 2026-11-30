using System.Xml.Linq;

namespace CameraReader;

internal static class GigEFeatures
{
    public const int Width = 0x1000;
    public const int Height = 0x1004;
    public const int PixelFormat = 0x1008;
    public const int PayloadSize = 0x100c;
    public const int Acquisition = 0x1010;
    public const int TriggerMode = 0x1014;
    public const int TriggerSoftware = 0x1018;
    public const int PacketSize = 0x0d04;
    public const uint Rgb8 = 0x02180014;

    public static string Describe()
    {
        XNamespace ns = "http://www.genicam.org/GenApi/Version_1_1";
        XElement Element(string name, object value) => new(ns + name, value);
        XElement Node(string type, string name, params object[] content) =>
            new(ns + type, new XAttribute("Name", name), content);
        XElement Category(string name, params string[] features) =>
            Node("Category", name, features.Select(feature => Element("pFeature", feature)));
        XElement Register(string name, int address, int length, bool writable, bool text = false) =>
            Node(text ? "StringReg" : "IntReg", name,
                Element("Address", $"0x{address:X}"), Element("Length", length),
                Element("AccessMode", writable ? "RW" : "RO"), Element("pPort", "Device"),
                text ? Array.Empty<XElement>() : new[] { Element("Sign", "Unsigned"), Element("Endianess", "BigEndian") });
        XElement Enum(string name, object value, params (string Name, uint Value)[] entries) =>
            Node("Enumeration", name,
                entries.Select(entry => Node("EnumEntry", entry.Name, Element("Value", entry.Value))),
                value);
        XElement Command(string name, string register, int value) =>
            Node("Command", name, Element("pValue", register), Element("CommandValue", value));

        return new XElement(ns + "RegisterDescription",
            new XAttribute("ModelName", "Cognex GigE Bridge"), new XAttribute("VendorName", "CameraReader"),
            new XAttribute("StandardNameSpace", "GEV"), new XAttribute("SchemaMajorVersion", 1),
            new XAttribute("SchemaMinorVersion", 1), new XAttribute("SchemaSubMinorVersion", 0),
            new XAttribute("MajorVersion", 1), new XAttribute("MinorVersion", 0),
            new XAttribute("SubMinorVersion", 0), new XAttribute("ProductGuid", "CRIDGE01"),
            new XAttribute("VersionGuid", "CRVERSION01"),
            Category("Root", "DeviceControl", "ImageFormatControl", "AcquisitionControl", "TransportLayerControl"),
            Category("DeviceControl", "DeviceVendorName", "DeviceModelName", "DeviceSerialNumber", "DeviceVersion"),
            Category("ImageFormatControl", "Width", "Height", "OffsetX", "OffsetY", "PixelFormat"),
            Category("AcquisitionControl", "AcquisitionMode", "AcquisitionStart", "AcquisitionStop",
                "TriggerSelector", "TriggerMode", "TriggerSource", "TriggerSoftware"),
            Category("TransportLayerControl", "PayloadSize", "GevSCPSPacketSize"),
            Register("DeviceVendorName", 0x48, 32, false, text: true),
            Register("DeviceModelName", 0x68, 32, false, text: true),
            Register("DeviceSerialNumber", 0xd8, 16, false, text: true),
            Register("DeviceVersion", 0x88, 32, false, text: true),
            Register("Width", Width, 4, false),
            Register("Height", Height, 4, false),
            Node("Integer", "OffsetX", Element("Value", 0)),
            Node("Integer", "OffsetY", Element("Value", 0)),
            Register("PixelFormatRegister", PixelFormat, 4, false),
            Enum("PixelFormat", Element("pValue", "PixelFormatRegister"), ("RGB8Packed", Rgb8)),
            Enum("AcquisitionMode", Element("Value", 2), ("Continuous", 2)),
            Register("AcquisitionRegister", Acquisition, 4, true),
            Command("AcquisitionStart", "AcquisitionRegister", 1),
            Command("AcquisitionStop", "AcquisitionRegister", 0),
            Enum("TriggerSelector", Element("Value", 0), ("FrameStart", 0)),
            Register("TriggerModeRegister", TriggerMode, 4, true),
            Enum("TriggerMode", Element("pValue", "TriggerModeRegister"), ("Off", 0), ("On", 1)),
            Enum("TriggerSource", Element("Value", 7), ("Software", 7)),
            Register("TriggerSoftwareRegister", TriggerSoftware, 4, true),
            Command("TriggerSoftware", "TriggerSoftwareRegister", 1),
            Register("PayloadSize", PayloadSize, 4, false),
            Register("GevSCPSPacketSize", PacketSize, 4, true),
            Node("Integer", "TLParamsLocked", Element("Value", 0), Element("Min", 0), Element("Max", 1)),
            Node("Port", "Device")).ToString(SaveOptions.DisableFormatting);
    }
}
