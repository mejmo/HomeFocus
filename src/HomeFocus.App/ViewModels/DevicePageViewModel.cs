using CommunityToolkit.Mvvm.ComponentModel;
using HomeFocus.App.Services;
using HomeFocus.Core.Reports;

namespace HomeFocus.App.ViewModels;

/// <summary>A report page with the All / PC / Phone switch; the switch shows only once a phone is paired.</summary>
public abstract partial class DevicePageViewModel : PageViewModel
{
    [ObservableProperty] private DeviceFilter _devices = DeviceFilter.All;
    [ObservableProperty] private bool _hasPhones;

    public bool IsAllDevices { get => Devices == DeviceFilter.All; set { if (value) Devices = DeviceFilter.All; } }
    public bool IsPcOnly { get => Devices == DeviceFilter.Pc; set { if (value) Devices = DeviceFilter.Pc; } }
    public bool IsPhoneOnly { get => Devices == DeviceFilter.Phone; set { if (value) Devices = DeviceFilter.Phone; } }

    partial void OnDevicesChanged(DeviceFilter value)
    {
        OnPropertyChanged(nameof(IsAllDevices));
        OnPropertyChanged(nameof(IsPcOnly));
        OnPropertyChanged(nameof(IsPhoneOnly));
        Refresh();
    }

    /// <summary>Updates <see cref="HasPhones"/>; without a phone the filter falls back to all devices.</summary>
    protected void ReadPhones()
    {
        HasPhones = AppServices.Instance.Devices.PhoneIds().Count > 0;
        if (!HasPhones && Devices != DeviceFilter.All)
        {
#pragma warning disable MVVMTK0034 // set the field: no refresh loop from inside Refresh
            _devices = DeviceFilter.All;
#pragma warning restore MVVMTK0034
            OnPropertyChanged(nameof(Devices));
            OnPropertyChanged(nameof(IsAllDevices));
            OnPropertyChanged(nameof(IsPcOnly));
            OnPropertyChanged(nameof(IsPhoneOnly));
        }
    }
}
