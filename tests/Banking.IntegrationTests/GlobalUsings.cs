extern alias Gateway;
extern alias NotificationsService;

// Every host has a global class named Program, made from its top-level statements. Program is the API's.
global using GatewayProgram = Gateway::Program;
global using ServiceProgram = NotificationsService::Program;
