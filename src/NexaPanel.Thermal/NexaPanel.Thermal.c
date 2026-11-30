#include <ntddk.h>
#include <wdf.h>
#include <intrin.h>
#include "thermal_reading.h"

enum {
    ThermalDeviceType = 0x8000,
    ReadTemperature = CTL_CODE(ThermalDeviceType, 0x800, METHOD_BUFFERED, FILE_READ_ACCESS),
    IntelTemperatureTarget = 0x1a2,
    IntelPackageThermalStatus = 0x1b1
};

typedef struct {
    ULONG Version;
    LONG Celsius;
} TEMPERATURE_READING;

C_ASSERT(sizeof(TEMPERATURE_READING) == 8);

DRIVER_INITIALIZE DriverEntry;
EVT_WDF_DRIVER_UNLOAD ThermalUnload;
EVT_WDF_IO_QUEUE_IO_DEVICE_CONTROL ThermalDeviceControl;

static BOOLEAN SupportsPackageSensor(VOID)
{
    int cpu[4];
    __cpuid(cpu, 0);
    if (cpu[0] < 6 || cpu[1] != 0x756e6547 || cpu[3] != 0x49656e69 || cpu[2] != 0x6c65746e)
        return FALSE;

    __cpuid(cpu, 1);
    if ((cpu[0] & 0x0fff0ff0) != 0x000906e0 || !(cpu[3] & (1 << 5)))
        return FALSE;

    __cpuid(cpu, 6);
    return (cpu[0] & (1 << 6)) != 0;
}

static NTSTATUS ReadPackageTemperature(LONG *Celsius)
{
    ULONG target;
    ULONG status;
    int temperature;
    if (!SupportsPackageSensor())
        return STATUS_NOT_SUPPORTED;

    __try {
        target = (ULONG)__readmsr(IntelTemperatureTarget);
        status = (ULONG)__readmsr(IntelPackageThermalStatus);
    }
    __except (EXCEPTION_EXECUTE_HANDLER) {
        return STATUS_DEVICE_NOT_READY;
    }

    if (!DecodePackageTemperature(target, status, &temperature))
        return STATUS_DEVICE_NOT_READY;

    *Celsius = temperature;
    return STATUS_SUCCESS;
}

VOID ThermalDeviceControl(
    WDFQUEUE Queue,
    WDFREQUEST Request,
    size_t OutputBufferLength,
    size_t InputBufferLength,
    ULONG Code)
{
    PVOID buffer;
    TEMPERATURE_READING reading = { 1, 0 };
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    UNREFERENCED_PARAMETER(Queue);
    UNREFERENCED_PARAMETER(OutputBufferLength);

    if (Code == ReadTemperature && InputBufferLength == 0) {
        status = WdfRequestRetrieveOutputBuffer(Request, sizeof(reading), &buffer, NULL);
        if (NT_SUCCESS(status)) {
            status = ReadPackageTemperature(&reading.Celsius);
            if (NT_SUCCESS(status)) {
                RtlCopyMemory(buffer, &reading, sizeof(reading));
                WdfRequestCompleteWithInformation(Request, status, sizeof(reading));
                return;
            }
        }
    }
    WdfRequestComplete(Request, status);
}

VOID ThermalUnload(WDFDRIVER Driver)
{
    UNREFERENCED_PARAMETER(Driver);
}

NTSTATUS DriverEntry(PDRIVER_OBJECT DriverObject, PUNICODE_STRING RegistryPath)
{
    DECLARE_CONST_UNICODE_STRING(permissions, L"D:P(A;;GA;;;SY)(A;;GA;;;BA)(A;;GR;;;IU)");
    DECLARE_CONST_UNICODE_STRING(deviceName, L"\\Device\\NexaPanelThermal");
    DECLARE_CONST_UNICODE_STRING(symbolicLink, L"\\DosDevices\\Global\\NexaPanelThermal");
    WDF_DRIVER_CONFIG config;
    WDFDRIVER driver;
    PWDFDEVICE_INIT init;
    WDFDEVICE device;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_IO_QUEUE_CONFIG queue;
    NTSTATUS status;
    SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX package;
    ULONG packageBytes = sizeof(package);

    if (!SupportsPackageSensor())
        return STATUS_NOT_SUPPORTED;
    status = KeQueryLogicalProcessorRelationship(NULL, RelationProcessorPackage, &package, &packageBytes);
    if (!NT_SUCCESS(status) || packageBytes != package.Size)
        return STATUS_NOT_SUPPORTED;

    WDF_DRIVER_CONFIG_INIT(&config, WDF_NO_EVENT_CALLBACK);
    config.DriverInitFlags = WdfDriverInitNonPnpDriver;
    config.EvtDriverUnload = ThermalUnload;
    status = WdfDriverCreate(DriverObject, RegistryPath, WDF_NO_OBJECT_ATTRIBUTES, &config, &driver);
    if (!NT_SUCCESS(status))
        return status;

    init = WdfControlDeviceInitAllocate(driver, &permissions);
    if (init == NULL)
        return STATUS_INSUFFICIENT_RESOURCES;

    WdfDeviceInitSetDeviceType(init, ThermalDeviceType);
    WdfDeviceInitSetCharacteristics(init, FILE_DEVICE_SECURE_OPEN, FALSE);
    status = WdfDeviceInitAssignName(init, &deviceName);
    if (!NT_SUCCESS(status)) {
        WdfDeviceInitFree(init);
        return status;
    }

    WDF_OBJECT_ATTRIBUTES_INIT(&attributes);
    attributes.ExecutionLevel = WdfExecutionLevelPassive;
    status = WdfDeviceCreate(&init, &attributes, &device);
    if (!NT_SUCCESS(status)) {
        if (init != NULL)
            WdfDeviceInitFree(init);
        return status;
    }

    WDF_IO_QUEUE_CONFIG_INIT_DEFAULT_QUEUE(&queue, WdfIoQueueDispatchSequential);
    queue.EvtIoDeviceControl = ThermalDeviceControl;
    status = WdfIoQueueCreate(device, &queue, WDF_NO_OBJECT_ATTRIBUTES, WDF_NO_HANDLE);
    if (NT_SUCCESS(status))
        status = WdfDeviceCreateSymbolicLink(device, &symbolicLink);
    if (!NT_SUCCESS(status)) {
        WdfObjectDelete(device);
        return status;
    }

    WdfControlFinishInitializing(device);
    return STATUS_SUCCESS;
}
