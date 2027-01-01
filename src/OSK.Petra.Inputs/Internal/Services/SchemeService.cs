using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using OSK.Operations.Outputs;
using OSK.Operations.Outputs.Models;
using OSK.Petra.Inputs.Abstractions;
using OSK.Petra.Inputs.Abstractions.Configuration;
using OSK.Petra.Inputs.Abstractions.Runtime;
using OSK.Petra.Inputs.Models;
using OSK.Petra.Inputs.Notifications;
using OSK.Petra.Inputs.Ports;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OSK.Petra.Inputs.Abstractions.Devices;

namespace OSK.Petra.Inputs.Internal.Services;

internal partial class SchemeService(IInputSystemConfigurationProvider configurationProvider, ISchemeRepository schemeRepository, IUserManager userManager, IInputSystemNotifier systemNotifier,
    IDeviceCatalogProvider deviceCatalogProvider, IServiceProvider serviceProvider, ILogger<SchemeService> logger): IInternalSchemeService
{
    #region Variables

    /// <summary>
    /// A cache data storage for the input schemes. It is ordered by:
    /// - Input Configuration Id
    /// - Action Definition Id
    /// - Scheme Name
    /// </summary>
    private readonly Dictionary<string, Dictionary<string, Dictionary<string, InputScheme>>> _customSchemeLookup = [];

    /// <summary>
    /// A cache data storage for user preferences. It is ordered by:
    /// - User Id
    /// - Input Configuration Id
    /// - Definition Name
    /// </summary>
    private readonly Dictionary<int, Dictionary<string, Dictionary<string, PreferredInputScheme>>> _userPreferredSchemesLookup = [];

    internal readonly Dictionary<int, InputScheme> _activeUserSchemesLookup = [];

    #endregion

    #region ISchemeService

    public bool AllowCustomSchemes => schemeRepository.AllowCustomSchemes;

    public PreferredInputScheme? GetPreferredInputScheme(int userId, string inputConfigurationId, string definitionName)
        => !string.IsNullOrWhiteSpace(inputConfigurationId) && !string.IsNullOrWhiteSpace(definitionName)
            && _userPreferredSchemesLookup.TryGetValue(userId, out var inputConfigurationSchemeLookup) && inputConfigurationSchemeLookup.TryGetValue(inputConfigurationId, out var definitionSchemeLookup)
            && definitionSchemeLookup.TryGetValue(definitionName, out var scheme)
            ? scheme
            : null;

    public IEnumerable<InputScheme> GetInputSchemes(string inputConfigurationId, string definitionName)
        => (configurationProvider.Configuration.GetInputConfiguration(inputConfigurationId)?.Schemes.Where(scheme => scheme.DefinitionName.Equals(definitionName, StringComparison.OrdinalIgnoreCase)) ?? [])
            .Concat(GetCustomInputSchemes(inputConfigurationId, definitionName));

    public async Task<Output<ISchemeEditor>> GetSchemeEditorAsync(int userId, CancellationToken cancellation = default)
    {
        var user = userManager.GetUser(userId);
        if (user is null)
        {
            return Out.DataNotFound<ISchemeEditor>($"No user was found for id {userId}");
        }

        var getCatalogOutput = await deviceCatalogProvider.GetCatalogAsync(cancellation);
        if (!getCatalogOutput.IsSuccessful)
        {
            return getCatalogOutput.As<ISchemeEditor>();
        }

        var editor = ActivatorUtilities.CreateInstance<SchemeEditor>(serviceProvider, user, getCatalogOutput.Data);

        return Out.Success((ISchemeEditor)editor);
    }

    public async Task<IEnumerable<InputGlyph>> GetGlyphsForUserActionAsync(int userId, string actionName, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(actionName))
        {
            return [];
        }

        var getDeviceCatalog = await deviceCatalogProvider.GetCatalogAsync(cancellationToken);
        if (!getDeviceCatalog.IsSuccessful)
        {
            return [];
        }

        var activeScheme = GetActiveSchemeForUser(userId);
        if (activeScheme is null)
        {
            return [];
        }

        var matchedInputs = activeScheme.DeviceMaps.SelectMany(deviceMap => deviceMap.InputMaps.Select(map => new { deviceMap.DeviceIdentity, InputMap = map }))
                                                   .Where(deviceMapPair => deviceMapPair.InputMap.Action.Name.Equals(actionName, StringComparison.OrdinalIgnoreCase));
        if (matchedInputs.Any())
        {
            var matchedDeviceInput = matchedInputs.First();

            var device = getDeviceCatalog.Data.GetDevice(matchedDeviceInput.DeviceIdentity);
            if (device is null)
            {
                return [];
            }

            var deviceInput = device.GetInput(matchedDeviceInput.InputMap.InputId);
            return deviceInput is null
                ? []
                : [await deviceInput.GetGlyphAsync(cancellationToken)];
        }

        var virtualInputs = activeScheme.VirtualMaps.Where(map => map.Action.Name.Equals(actionName, StringComparison.OrdinalIgnoreCase));
        if (!virtualInputs.Any())
        {
            return [];
        }

        var matchedVirtualInput = virtualInputs.First();
        return await matchedVirtualInput.VirtualInput.GetGlyphsAsync(getDeviceCatalog.Data, cancellationToken);
    }

    public InputScheme? GetActiveSchemeForUser(int userId)
    {
        var user = userManager.GetUser(userId);
        if (user is null)
        {
            return null;
        }

        return _activeUserSchemesLookup.TryGetValue(userId, out var activeScheme)
            ? activeScheme
            : null;
    }

    public Output<InputScheme> SetActiveSchemeForDevice(int userId, DeviceIdentity deviceIdentity)
    {
        var user = userManager.GetUser(userId);
        if (user is null)
        {
            return Out.DataNotFound<InputScheme>($"No user with the id {userId} exists.");
        }

        var definition = configurationProvider.Configuration.GetDefinition(user.ActiveDefinitionName) ?? configurationProvider.Configuration.Definitions.First(definition => definition.IsDefault);
        if (_activeUserSchemesLookup.TryGetValue(userId, out var activeScheme))
        {
            if (!activeScheme.DefinitionName.Equals(definition.Name, StringComparison.OrdinalIgnoreCase))
            {
                _activeUserSchemesLookup.Remove(userId);
            }
            else if (activeScheme.ContainsTopology(deviceIdentity.TopologyName))
            {
                return Out.Success(activeScheme);
            }
        }

        var inputConfiguration = configurationProvider.Configuration.GetBestFitInputConfiguration(deviceIdentity, definition.Name);
        if (inputConfiguration is null)
        {
            return Out.InvalidRequest<InputScheme>($"No input configuration exists that supports the device identity {deviceIdentity} for the action definition {definition.Name}.");
        }

        return Out.Updated(ActivateScheme(user, definition, inputConfiguration));
    }

    public async Task<Output> SavePreferredSchemeAsync(PreferredInputScheme scheme, CancellationToken cancellationToken = default)
    {
        if (!IsValidUserId(scheme.UserId))
        {
            return Out.InvalidRequest($"The provided user id must be between 1 and the max users ({configurationProvider.Configuration.JoinPolicy.MaxUsers}) for the input system.");
        }

        if (string.IsNullOrWhiteSpace(scheme.DefinitionName))
        {
            return Out.InvalidRequest("Definition name can not be empty.");
        }

        var definition = configurationProvider.Configuration.GetDefinition(scheme.DefinitionName);
        if (definition is null)
        {
            return Out.DataNotFound($"No input definition with the name '{scheme.DefinitionName}' exists.");
        }

        if (string.IsNullOrWhiteSpace(scheme.SchemeName))
        {
            return Out.InvalidRequest("Scheme name can not be empty.");
        }

        if (configurationProvider.Configuration.GetInputConfiguration(scheme.ConfigurationId) is null)
        {
            return Out.DataNotFound($"No input scheme named '{scheme.SchemeName}' exists for the definition '{scheme.DefinitionName}' for the input  '{scheme.ConfigurationId}'");
        }

        var saveOutput = await schemeRepository.SavePreferredSchemeAsync(scheme, cancellationToken);
        if (!saveOutput.IsSuccessful)
        {
            return saveOutput;
        }

        CachePreferredScheme(scheme);
        RefreshActiveSchemes();
        return Out.Success();
    }

    public async Task<Output> SaveCustomSchemeAsync(CustomInputScheme scheme, SchemeSavePermissions savePermissions, CancellationToken cancellationToken = default)
    {
        if (scheme is null)
        {
            throw new ArgumentNullException(nameof(scheme));
        }

        if (!AllowCustomSchemes)
        {
            return Out.InvalidRequest("Custom input schemes are not allowed with the input system. If it is desired, please register a scheme repository that can support it.");
        }

        var schemeValidation = InputSystemConfigurationValidator.ValidateCustomScheme(configurationProvider.Configuration, scheme, ignoreDuplicateSchemeValidation: savePermissions is SchemeSavePermissions.Overwrite);
        if (!schemeValidation.IsValid)
        {
            return schemeValidation.Result is InputConfigurationValidation.DuplicateData
                ? Out.DuplicateData($"The scheme name {scheme.Name} already exists on input definition {scheme.DefinitionName}, if overwriting is desired then ensure the save flag is set correctly.")
                : Out.InvalidRequest($"There was a validation error with the custom scheme: {Environment.NewLine}{schemeValidation.Message}");
        }

        if (savePermissions is not SchemeSavePermissions.Overwrite
            && GetCustomInputSchemes(InputConfiguration.GetConfigurationId(scheme.GetDeviceIdentities()), scheme.DefinitionName).Any(customScheme => customScheme.Name.Equals(scheme.Name, StringComparison.OrdinalIgnoreCase)))
        {
            return Out.DuplicateData($"The scheme name {scheme.Name} already exists on input definition {scheme.DefinitionName}, if overwriting is desired then ensure the save flag is set correctly.");
        }

        var saveOutput = await schemeRepository.SaveCustomInputScheme(scheme, cancellationToken);
        if (!saveOutput.IsSuccessful)
        {
            return saveOutput;
        }

        CacheCustomScheme(scheme);
        RefreshActiveSchemes();
        return Out.Success();
    }

    public async Task<Output> DeleteCustomSchemeAsync(string definitionName, string schemeName, CancellationToken cancellationToken = default)
    {
        if (!AllowCustomSchemes
            || string.IsNullOrWhiteSpace(definitionName)
            || string.IsNullOrWhiteSpace(schemeName)
            || configurationProvider.Configuration.GetDefinition(definitionName) is null)
        {
            return Out.Success();
        }

        var deleteOutput = await schemeRepository.DeleteCustomSchemeAsync(definitionName, schemeName, cancellationToken);
        if (!deleteOutput.IsSuccessful)
        {
            return deleteOutput;
        }

        foreach (var definitionSchemeLookup in _customSchemeLookup.Values)
        {
            if (definitionSchemeLookup.TryGetValue(definitionName, out var schemeLookup))
            {
                schemeLookup.Remove(schemeName);
            }
        }

        RefreshActiveSchemes();
        return deleteOutput;
    }

    public async Task<Output> LoadSchemeConfigurationAsync(CancellationToken cancellationToken = default)
    {
        _customSchemeLookup.Clear();
        _userPreferredSchemesLookup.Clear();
        _activeUserSchemesLookup.Clear();

        // Custom schemes are loaded first, since they can be the preferred scheme of a user
        if (schemeRepository.AllowCustomSchemes)
        {
            var getCustomSchemesOutput = await schemeRepository.GetCustomSchemesAsync(cancellationToken);
            if (getCustomSchemesOutput.IsSuccessful)
            {
                foreach (var customScheme in getCustomSchemesOutput.Data)
                {
                    CacheCustomScheme(customScheme);
                }
            }
            else
            {
                LogLoadCustomSchemesFailedWarning(logger, getCustomSchemesOutput.GetErrorString());
            }
        }

        var getUserPreferredSchemes = await schemeRepository.GetPreferredSchemesAsync(cancellationToken);
        if (getUserPreferredSchemes.IsSuccessful)
        {
            // Only take one preferred scheme for each definition, even if the repository returns multiples.
            // There should only ever be 1 preferred scheme per definition, so multiples would indicate either a
            // mistake in the repository or some malicious intent
            foreach (var userPreferredScheme in getUserPreferredSchemes.Data.Where(preferredScheme
                => IsValidUserId(preferredScheme.UserId)
                    && configurationProvider.Configuration.GetInputConfiguration(preferredScheme.ConfigurationId) is not null
                    && GetInputSchemes(preferredScheme.ConfigurationId, preferredScheme.DefinitionName).Any(scheme => scheme.Name.Equals(preferredScheme.SchemeName, StringComparison.OrdinalIgnoreCase))))
            {
                CachePreferredScheme(userPreferredScheme);
            }
        }
        else
        {
            LogLoadActiveInputFailedWarning(logger, getUserPreferredSchemes.GetErrorString());
        }

        return Out.Success();
    }

    #endregion

    #region Helpers

    private IEnumerable<InputScheme> GetCustomInputSchemes(string inputConfigurationId, string definitionName)
        => _customSchemeLookup.TryGetValue(inputConfigurationId, out var definitionSchemeLookup) && definitionSchemeLookup.TryGetValue(definitionName, out var schemeLookup)
            ? schemeLookup.Values
            : [];

    private bool IsValidUserId(int userId)
        => userId >= 1 && userId <= configurationProvider.Configuration.JoinPolicy.MaxUsers;

    private void CachePreferredScheme(PreferredInputScheme scheme)
    {
        if (!_userPreferredSchemesLookup.TryGetValue(scheme.UserId, out var inputConfigurationSchemeLookup))
        {
            inputConfigurationSchemeLookup = [];
            _userPreferredSchemesLookup[scheme.UserId] = inputConfigurationSchemeLookup;
        }
        if (!inputConfigurationSchemeLookup.TryGetValue(scheme.ConfigurationId, out var definitionSchemeLookup))
        {
            definitionSchemeLookup = new(StringComparer.OrdinalIgnoreCase);
            inputConfigurationSchemeLookup[scheme.ConfigurationId] = definitionSchemeLookup;
        }

        definitionSchemeLookup[scheme.DefinitionName] = scheme;
    }

    private void CacheCustomScheme(CustomInputScheme scheme)
    {
        var definition = configurationProvider.Configuration.GetDefinition(scheme.DefinitionName);
        if (definition is null)
        {
            return;
        }

        var configurationId = InputConfiguration.GetConfigurationId(scheme.GetDeviceIdentities());
        if (!_customSchemeLookup.TryGetValue(configurationId, out var configurationSchemeLookup))
        {
            configurationSchemeLookup = new(StringComparer.OrdinalIgnoreCase);
            _customSchemeLookup[configurationId] = configurationSchemeLookup;
        }
        if (!configurationSchemeLookup.TryGetValue(definition.Name, out var definitionSchemeLookup))
        {
            definitionSchemeLookup = new(StringComparer.OrdinalIgnoreCase);
            configurationSchemeLookup[definition.Name] = definitionSchemeLookup;
        }

        // A repository can only store the names of actions, so the scheme must use the actions of the definition to be able to run them
        var deviceMaps = scheme.DeviceMaps.Select(deviceMap => new DeviceInputMap()
        {
            DeviceIdentity = deviceMap.DeviceIdentity,
            InputMaps = [.. deviceMap.InputMaps.Select(map => new { Action = definition.GetAction(map.Action.Name), map.InputId })
                                               .Where(map => map.Action is not null)
                                               .Select(map => new DeviceInputActionMap(map.Action!, map.InputId))]
        });
        definitionSchemeLookup[scheme.Name] = new InputScheme(definition.Name, scheme.Name, deviceMaps, isDefault: false, isCustom: true);
    }

    private void RefreshActiveSchemes()
    {
        foreach (var (userId, activeScheme) in _activeUserSchemesLookup.ToArray())
        {
            var user = userManager.GetUser(userId);
            var definition = configurationProvider.Configuration.GetDefinition(activeScheme.DefinitionName);
            var inputConfiguration = configurationProvider.Configuration.GetInputConfiguration(InputConfiguration.GetConfigurationId(activeScheme.GetDeviceIdentities()));
            if (user is not null && definition is not null && inputConfiguration is not null
                && !ReferenceEquals(GetActiveScheme(userId, definition, inputConfiguration), activeScheme))
            {
                ActivateScheme(user, definition, inputConfiguration);
            }
        }
    }

    private InputScheme ActivateScheme(IInputUser user, ActionDefinition definition, InputConfiguration inputConfiguration)
    {
        var activeScheme = GetActiveScheme(user.Id, definition, inputConfiguration);
        _activeUserSchemesLookup[user.Id] = activeScheme;

        if (logger.IsEnabled(LogLevel.Information))
        {
            LogNewActiveSchemeInformation(logger, user.Id, inputConfiguration.GetDisplayName(), definition.Name, activeScheme.Name);
        }

        systemNotifier.Notify(new UserActiveSchemeChangeNotification(user, inputConfiguration, definition.Name, activeScheme.Name));
        return activeScheme;
    }

    private InputScheme GetActiveScheme(int userId, ActionDefinition definition, InputConfiguration inputConfiguration)
    {
        var schemes = GetInputSchemes(inputConfiguration.Id, definition.Name).ToArray();
        var preferredScheme = GetPreferredInputScheme(userId, inputConfiguration.Id, definition.Name);

        return schemes.FirstOrDefault(scheme => preferredScheme is not null && scheme.Name.Equals(preferredScheme.Value.SchemeName, StringComparison.OrdinalIgnoreCase))
            ?? schemes.First(scheme => scheme.IsDefault);
    }

    #endregion

    #region Logging

    [LoggerMessage(eventId: 1, LogLevel.Warning, "An error was encountered when attempting to get active input schemes, using an empty list; error: {error}")]
    private static partial void LogLoadActiveInputFailedWarning(ILogger logger, string error);

    [LoggerMessage(eventId: 2, LogLevel.Warning, "An error was encountered when attmepting to get custom input shcemes, using an empty list; error: {error}")]
    private static partial void LogLoadCustomSchemesFailedWarning(ILogger logger, string error);

    [LoggerMessage(eventId: 3, LogLevel.Information, "User {userId} has changed the active scheme to {activeSchemeName} for action definition {definitionName}, for the device(s): '{deviceNames}'.")]
    private static partial void LogNewActiveSchemeInformation(ILogger logger, int userId, string deviceNames, string definitionName, string activeSchemeName);

    #endregion
}
