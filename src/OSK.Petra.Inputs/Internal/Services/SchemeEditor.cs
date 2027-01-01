using System;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OSK.DataStructures;
using OSK.Operations.Outputs;
using OSK.Operations.Outputs.Models;
using OSK.Petra.Inputs.Abstractions;
using OSK.Petra.Inputs.Abstractions.Configuration;
using OSK.Petra.Inputs.Models;
using OSK.Petra.Inputs.Ports;
using OSK.Petra.Inputs.Internal.Models;
using System.Diagnostics;
using OSK.Petra.Inputs.Abstractions.Runtime;
using System.Collections.Generic;
using OSK.Petra.Inputs.Notifications;
using OSK.Petra.Inputs.Abstractions.Devices;

namespace OSK.Petra.Inputs.Internal.Services;

internal class SchemeEditor: ISchemeEditor
{
    #region Variables

    private InputAction? _targetAction;
    private TimeSpan? _captureTimeout;

    private readonly IInputUser _user;
    private readonly ISchemeService _schemeService;
    private readonly IInputSystemConfigurationProvider _inputConfigurationProvider;
    private readonly IUserManager _userManager;
    private readonly IInputSystemNotifier _systemNotifier;
    private readonly DeviceCatalog _deviceCatalog;

    private SelectedScheme _selectedScheme;

    private Dictionary<DeviceTopologyName, IDeviceDescriptor> _deviceSchemeDescriptors = [];

    #endregion

    #region Constructors

    public SchemeEditor(IInputUser user, DeviceCatalog deviceCatalog, ISchemeService schemeService, IInputSystemConfigurationProvider inputConfigurationProvider,
        IUserManager userManager, IInputSystemNotifier systemNotifier) 
    {
        _user = user ?? throw new ArgumentNullException(nameof(user));
        _deviceCatalog = deviceCatalog ?? throw new ArgumentNullException(nameof(deviceCatalog));
        _schemeService = schemeService ?? throw new ArgumentNullException(nameof(schemeService));
        _inputConfigurationProvider = inputConfigurationProvider ?? throw new ArgumentNullException(nameof(inputConfigurationProvider));
        _userManager = userManager ?? throw new ArgumentNullException(nameof(userManager));
        _systemNotifier = systemNotifier ?? throw new ArgumentNullException(nameof(systemNotifier));

        UpdateNavigators();
        UpdateSelectedScheme(isNew: false, readOnlyOverride: null);

        systemNotifier.OnSystemNotification += systemNotification =>
        {
            switch (systemNotification)
            {
                case SchemeEditorInputCapturedNotification inputCapturedNotification:
                    CaptureInput(inputCapturedNotification.UserId, inputCapturedNotification.DeviceIdentity, inputCapturedNotification.Input);
                    break;
                case SchemeEditorInputCaptureTimeoutNotification inputCaptureTimeoutNotification when inputCaptureTimeoutNotification.UserId == _user.Id:
                    _targetAction = null;
                    break;
            }
        };
    }

    #endregion

    #region ISchemeEditor

    public event Action<SchemeEditorUpdateTarget>? EditorUpdated;

    public ISelectedScheme SelectedScheme => _selectedScheme;

    public bool AllowCustomScheme => _schemeService.AllowCustomSchemes;

    public ICollectionNavigator<InputConfiguration> InputConfigurationNavigator { get; private set; }

    public ICollectionNavigator<ActionDefinition> DefinitionNavigator { get; private set; }

    public ICollectionNavigator<InputScheme> SchemeNavigator { get; private set; }

    public DevicePage? GetDevicePage(DeviceTopologyName topologyName)
        => _deviceCatalog.GetPage(topologyName);

    public Output InitiateInputCapture(InputAction action, TimeSpan? captureTimeout = null)
    {
        if (action is null)
        {
            throw new ArgumentNullException(nameof(action));
        }

        if (_targetAction is not null)
        {
            return Out.InvalidRequest($"The scheme editor is currently attempting to capture input for action '{_targetAction.Name}', please abort the capture before attempting to capture another action input.");
        }

        if (DefinitionNavigator.Current!.GetAction(action.Name) is null)
        {
            return Out.InvalidRequest($"The action '{action.Name}' is not a valid action for input capture, please ensure the action is valid and is associated wtih a definition.");
        }

        _targetAction = action;
        _captureTimeout = captureTimeout;
        _systemNotifier.Notify(new SchemeEditorInputCaptureInitiatedNotification(_user.Id, captureTimeout));
        return Out.Success();
    }

    public void AbortInputCapture()
    {
        if (_targetAction is null)
        {
            return;
        }

        _targetAction = null;
        _systemNotifier.Notify(new SchemeEditorInputCaptureTimeoutNotification(_user.Id));
    }

    public Output SetSchemeDevice(DeviceTopologyName topologyName, string deviceName)
    {
        var catalogPart = _deviceCatalog.GetPage(topologyName); 
        if (catalogPart is null)
        {
            return Out.InvalidRequest($"The topology '{topologyName}' is not supported and can not be used for schemes.");
        }

        if (string.IsNullOrWhiteSpace(deviceName) || deviceName.Equals("generic", StringComparison.OrdinalIgnoreCase))
        {
            return catalogPart.GenericDevice is null
                ? Out.InvalidRequest($"A generic device scheme was requested for the device topology '{topologyName}' but there is no generic device available.")
                : Out.Success(catalogPart.GenericDevice);
        }

        var deviceDescriptor = catalogPart.Devices.FirstOrDefault(device => device.Identity.Name.Equals(deviceName));
        if (deviceDescriptor is null)
        {
            return Out.InvalidRequest($"The device name '{deviceName}' is not a supported device and can not be used for schemes.");
        }

        _deviceSchemeDescriptors[topologyName] = deviceDescriptor;
        UpdateSelectedScheme(isNew: _selectedScheme.IsNew, readOnlyOverride: null);

        TryPubishEditorEvent(SchemeEditorUpdateTarget.DeviceSelection);

        return Out.Success();
    }

    public Output CreateNewScheme(int? inputConfigurationId = null)
    {
        if (!AllowCustomScheme)
        {
            return Out.InvalidRequest("Unable to create an input scheme as it is not supported.");
        }

        if (inputConfigurationId.HasValue && !InputConfigurationNavigator.TryNavigate(inputConfigurationId.Value))
        {
            return Out.InvalidRequest($"Unable to create an input scheme as there is no input configuration at index {inputConfigurationId}.");
        }

        UpdateSelectedScheme(isNew: true, readOnlyOverride: null);

        TryPubishEditorEvent(SchemeEditorUpdateTarget.NewScheme);

        return Out.Created();
    }

    public async Task<Output> DeleteSchemeAsync(CancellationToken cancellationToken = default)
    {
        if (SelectedScheme.IsReadonly)
        {
            return Out.InvalidRequest($"Unable to delete the input scheme '{_selectedScheme.Name}', that is associated with action definition '{DefinitionNavigator.Current!.Name}' and input configuration '{InputConfigurationNavigator.Current!.GetDisplayName()}' because it is read-only.");
        }

        var deleteOutput = await _schemeService.DeleteCustomSchemeAsync(DefinitionNavigator.Current!.Name, SelectedScheme.Name, cancellationToken);
        if (!deleteOutput.IsSuccessful)
        {
            return deleteOutput;
        }

        RefreshEditor(isNew: false);
        TryPubishEditorEvent(SchemeEditorUpdateTarget.DeleteScheme);

        return Out.Success();
    }

    public async Task<Output> SaveSchemeAsync(CancellationToken cancellationToken = default)
    {
        if (!AllowCustomScheme)
        {
            return Out.InvalidRequest("Unable to save a custom scheme since the backing repository does not allow it.");
        }
        if (!SelectedScheme.IsReadonly)
        {
            if (_selectedScheme.UnpairedActions.Count > 0)
            {
                return Out.InvalidRequest($"Unable to save scheme '{_selectedScheme.Name}' because it still has unpaired actions.");
            }

            var scheme = new CustomInputScheme()
            {
                DefinitionName = DefinitionNavigator.Current!.Name,
                Name = SelectedScheme.Name,
                DeviceMaps = [.. InputConfigurationNavigator.Current!.TopologyNames.Select(CreateDeviceMap)]
            };
            var savePermissions = SelectedScheme.IsNew ? SchemeSavePermissions.None : SchemeSavePermissions.Overwrite;

            var saveOutput = await _schemeService.SaveCustomSchemeAsync(scheme, savePermissions, cancellationToken);
            if (!saveOutput.IsSuccessful)
            {
                return saveOutput;
            }
        }

        if (_selectedScheme.InitiallyPreferred != _selectedScheme.IsPreferred)
        {
            var savePreferredOutput = await _schemeService.SavePreferredSchemeAsync(new PreferredInputScheme()
            {
                ConfigurationId = InputConfigurationNavigator.Current!.Id,
                DefinitionName = DefinitionNavigator.Current!.Name,
                SchemeName = _selectedScheme.Name,
                UserId = _user.Id
            }, cancellationToken);
            if (!savePreferredOutput.IsSuccessful)
            {
                return savePreferredOutput;
            }
        }

        RefreshEditor(isNew: false, schemeName: _selectedScheme.Name);
        TryPubishEditorEvent(SchemeEditorUpdateTarget.SaveScheme);

        return Out.Success();
    }

    #endregion

    #region Helpers

    internal void RefreshEditor(bool isNew, bool? readOnlyOverride = null, string? schemeName = null)
    {
        SetupSchemeNavigator(schemeName);
        UpdateSelectedScheme(isNew: isNew, readOnlyOverride: readOnlyOverride);
    }

    /// <summary>
    /// Creates a map for every device of the input configuration, even if it has no inputs, since the devices determine which input configuration a scheme belongs to
    /// </summary>
    private DeviceInputMap CreateDeviceMap(DeviceTopologyName topologyName)
        => new()
        {
            DeviceIdentity = _deviceSchemeDescriptors.TryGetValue(topologyName, out var device) ? device.Identity : new DeviceIdentity(topologyName),
            InputMaps = [.. _selectedScheme.ConfiguredInputMaps.Where(deviceMap => deviceMap.DeviceIdentity.TopologyName == topologyName).SelectMany(deviceMap => deviceMap.Items)]
        };

    private void CaptureInput(int userId, DeviceIdentity deviceIdentity, IDeviceInput input)
    {
        if (input is null)
        {
            throw new ArgumentNullException(nameof(input));
        }

        if (_targetAction is null)
        {
            return;
        }
        if (userId != _user.Id)
        {
            return;
        }
        if (!_deviceSchemeDescriptors.TryGetValue(deviceIdentity.TopologyName, out var expectedDevice)
            || (!expectedDevice.IsGenericDevice() && expectedDevice.Identity != deviceIdentity))
        {
            // The scheme does not use this device, so keep waiting for one that it does
            _systemNotifier.Notify(new SchemeEditorInputCaptureInitiatedNotification(_user.Id, _captureTimeout));
            return;
        }

        // The device can report a specific identity while the scheme is for a generic one
        _selectedScheme.SetInputMap(expectedDevice.Identity, _targetAction, input);
        _targetAction = null;
    }

    private void SetDefaultDeviceDescriptors(InputConfiguration? configuration)
    {
        if (configuration is null)
        {
            return;
        }

        _deviceSchemeDescriptors.Clear();
        foreach (var topologyName in configuration.TopologyNames)
        {
            var devicePage = GetDevicePage(topologyName);
            if (devicePage?.GenericDevice is not null)
            {
                _deviceSchemeDescriptors[topologyName] = devicePage.GenericDevice;
            }
        }
    }

    [MemberNotNull(nameof(InputConfigurationNavigator), nameof(DefinitionNavigator), nameof(SchemeNavigator))]
    private void UpdateNavigators()
    {
        SetupConfigurationNavigator();
        SetupDefinitionNavigator();
        SetupSchemeNavigator();
    }

    [MemberNotNull(nameof(InputConfigurationNavigator))]
    private void SetupConfigurationNavigator()
    {
        InputConfigurationNavigator = new CollectionNavigator<InputConfiguration>(_inputConfigurationProvider.Configuration.InputConfigurations, wrapNavigation: true);
        InputConfigurationNavigator.Navigated += navigationEvent =>
        {
            SetDefaultDeviceDescriptors(navigationEvent.Current);
            SetupDefinitionNavigator();
            SetupSchemeNavigator();

            UpdateSelectedScheme(isNew: false, readOnlyOverride: null);
            TryPubishEditorEvent(SchemeEditorUpdateTarget.InputConfigurationNavigation);
        };

        SetDefaultDeviceDescriptors(InputConfigurationNavigator.Current);
    }

    [MemberNotNull(nameof(DefinitionNavigator))]
    private void SetupDefinitionNavigator()
    {
        DefinitionNavigator = new CollectionNavigator<ActionDefinition>(_inputConfigurationProvider.Configuration.Definitions.Where(definition
            => InputConfigurationNavigator.Current!.Schemes.Any(scheme => scheme.DefinitionName.Equals(definition.Name, StringComparison.OrdinalIgnoreCase))), wrapNavigation: true);
        DefinitionNavigator.Navigated += _ =>
        {
            SetupSchemeNavigator();

            UpdateSelectedScheme(isNew: false, readOnlyOverride: null);
            TryPubishEditorEvent(SchemeEditorUpdateTarget.DefinitionNavigation);
        };
    }

    [MemberNotNull(nameof(SchemeNavigator))]
    private void SetupSchemeNavigator(string? schemeName = null)
    {
        var schemes = InputConfigurationNavigator.Current!.Schemes.Where(scheme => scheme.DefinitionName.Equals(DefinitionNavigator.Current!.Name, StringComparison.OrdinalIgnoreCase))
            .Concat(_schemeService.GetInputSchemes(InputConfigurationNavigator.Current.Id, DefinitionNavigator.Current!.Name).Where(scheme => scheme.IsCustom))
            .Distinct()
            .ToList();
        SchemeNavigator = new CollectionNavigator<InputScheme>(schemes, wrapNavigation: true);
        SchemeNavigator.TryNavigate(schemes.FindIndex(scheme => scheme.Name.Equals(schemeName, StringComparison.OrdinalIgnoreCase)));
        SchemeNavigator.Navigated += _ =>
        {
            UpdateSelectedScheme(isNew: false, readOnlyOverride: null);
            TryPubishEditorEvent(SchemeEditorUpdateTarget.SchemeNavigation);
        };
    }

    [MemberNotNull(nameof(_selectedScheme))]
    private void UpdateSelectedScheme(bool isNew, bool? readOnlyOverride)
    {
        Debug.Assert(InputConfigurationNavigator.Current is not null);
        Debug.Assert(DefinitionNavigator.Current is not null);
        Debug.Assert(SchemeNavigator.Current is not null);

        var preferredScheme = _schemeService.GetPreferredInputScheme(_user.Id, InputConfigurationNavigator.Current.Id, DefinitionNavigator.Current.Name);
        var isPreferred = !isNew && preferredScheme is not null && preferredScheme.Value.SchemeName.Equals(SchemeNavigator.Current.Name);

        var schemeName = isNew ? "New Scheme" : SchemeNavigator.Current.Name;
        var currentMaps = isNew
            ? []
            : SchemeNavigator.Current.DeviceMaps.Select(deviceMap => new DeviceMapPairing<DeviceInputActionMap>(
                _deviceSchemeDescriptors.TryGetValue(deviceMap.DeviceIdentity.TopologyName, out var device) ? device.Identity : deviceMap.DeviceIdentity, deviceMap.InputMaps));
        var availableInputs = _deviceSchemeDescriptors.Select(kvp => new DeviceMapPairing<IDeviceInput>(kvp.Value.Identity, kvp.Value.Inputs));

        _selectedScheme = new SelectedScheme(schemeName, readOnlyOverride.GetValueOrDefault(!isNew && !SchemeNavigator.Current.IsCustom), isPreferred, isNew, DefinitionNavigator.Current.Actions, availableInputs, currentMaps);
    }

    private void TryPubishEditorEvent(SchemeEditorUpdateTarget updateTarget)
    {
        EditorUpdated?.Invoke(updateTarget);
    }

    #endregion
}
