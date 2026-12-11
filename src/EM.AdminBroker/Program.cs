using EM.Windows;

if (args is [("--install" or "--revoke") and var operation, var sid])
    return AdministratorInstallation.Configure(operation == "--install", sid);
return await AdministratorBrokerHost.RunAsync(args);
