// Made by make_scripts.py from the scripts that all games share. Change those instead
#using scripts\shared\callbacks_shared;

#namespace integration;

function autoexec start()
{
    callback::on_start_gametype( &init_all );
}

function init_all()
{
    base_Init();
    shared_Init();
    commands_Init();
    zombies_Init();
    game_Init();
}

function base_Init()
{    
    thread base_Setup();
}

function base_Setup()
{
    level endon( "game_ended" );

    // setup default vars
    level.eventBus              = spawnstruct();
    level.eventBus.inVar        = "sv_iw4madmin_in";
    level.eventBus.outVar       = "sv_iw4madmin_out";
    level.eventBus.failKey      = "fail";
    level.eventBus.timeoutKey   = "timeout";
    level.eventBus.timeout      = 30;

    level.commonFunctions                           = spawnstruct();
    level.commonFunctions.setDvar                   = "SetDvarIfUninitialized";
    level.commonFunctions.getPlayerFromClientNum    = "GetPlayerFromClientNum";
    level.commonFunctions.getAllPlayers             = "GetAllPlayers";
    level.commonFunctions.waittillNotifyOrTimeout   = "WaittillNotifyOrTimeout";
    level.commonFunctions.getInboundData            = "GetInboundData";
    level.commonFunctions.getOutboundData           = "GetOutboundData";
    level.commonFunctions.setInboundData            = "SetInboundData";
    level.commonFunctions.setOutboundData           = "SetOutboundData";

    level.overrideMethods = [];
    level.overrideMethods[level.commonFunctions.setDvar]                 = &base__SetDvarIfEmpty;
    level.overrideMethods[level.commonFunctions.getPlayerFromClientNum]  = &base__GetPlayerFromClientNum;
    level.overrideMethods[level.commonFunctions.getAllPlayers]           = &base__GetAllPlayers;
    level.overrideMethods[level.commonFunctions.waittillNotifyOrTimeout] = &base__WaittillNotifyOrTimeout;
    level.overrideMethods[level.commonFunctions.getInboundData]  = &base__GetInboundData;
    level.overrideMethods[level.commonFunctions.getOutboundData] = &base__GetOutboundData;
    level.overrideMethods[level.commonFunctions.setInboundData]  = &base__SetInboundData;
    level.overrideMethods[level.commonFunctions.setOutboundData] = &base__SetOutboundData;

    level.busMethods = [];
    level.busMethods[level.commonFunctions.getInboundData]  = &base__GetInboundData;
    level.busMethods[level.commonFunctions.getOutboundData] = &base__GetOutboundData;
    level.busMethods[level.commonFunctions.setInboundData]  = &base__SetInboundData;
    level.busMethods[level.commonFunctions.setOutboundData] = &base__SetOutboundData;

    level.commonKeys = spawnstruct();
    level.commonKeys.enabled  = "sv_iw4madmin_integration_enabled";
    level.commonKeys.busMode  = "sv_iw4madmin_integration_busmode";
    level.commonKeys.busDir   = "sv_iw4madmin_integration_busdir";
    level.eventBus.inLocation = "";
    level.eventBus.outLocation = "";

    level.notifyTypes                                   = spawnstruct();
    level.notifyTypes.gameFunctionsInitialized          = "GameFunctionsInitialized";
    level.notifyTypes.sharedFunctionsInitialized        = "SharedFunctionsInitialized";
    level.notifyTypes.integrationBootstrapInitialized   = "IntegrationBootstrapInitialized";

    level.clientDataKey = "clientData";

    level.eventTypes                            = spawnstruct();
    level.eventTypes.eventAvailable             = "EventAvailable";
    level.eventTypes.clientDataReceived         = "ClientDataReceived";
    level.eventTypes.clientDataRequested        = "ClientDataRequested";
    level.eventTypes.setClientDataRequested     = "SetClientDataRequested";
    level.eventTypes.setClientDataCompleted     = "SetClientDataCompleted";
    level.eventTypes.executeCommandRequested    = "ExecuteCommandRequested";

    level.iw4madminIntegrationDebug = 0;

    // map the event type to the handler
    level.eventCallbacks = [];
    level.eventCallbacks[level.eventTypes.clientDataReceived]       = &base_OnClientDataReceived;
    level.eventCallbacks[level.eventTypes.executeCommandRequested]  = &base_OnExecuteCommand; 
    level.eventCallbacks[level.eventTypes.setClientDataCompleted]   = &base_OnSetClientDataCompleted;

    level.clientCommandCallbacks = [];
    level.clientCommandRusAsTarget = [];
    level.logger = spawnstruct();

    level.iw4madminIntegrationDebug = GetDvarInt( "sv_iw4madmin_integration_debug" );
    base_InitializeLogger();

    wait ( 0.05 * 2 ); // needed to give script engine time to propagate notifies

    level notify( level.notifyTypes.integrationBootstrapInitialized );
    level waittill( level.notifyTypes.gameFunctionsInitialized );

    base_LogDebug( "Integration received notify that game functions are initialized" );

    base__SetDvarIfUninitialized( level.eventBus.inVar, "" );
    base__SetDvarIfUninitialized( level.eventBus.outVar, "" );
    base__SetDvarIfUninitialized( level.commonKeys.enabled, 1 );
    base__SetDvarIfUninitialized( level.commonKeys.busMode, "rcon" );
    base__SetDvarIfUninitialized( level.commonKeys.busdir, "" );
    base__SetDvarIfUninitialized( "sv_iw4madmin_integration_debug", 0 );
    base__SetDvarIfUninitialized( "GroupSeparatorChar", "" );
    base__SetDvarIfUninitialized( "RecordSeparatorChar", "" );
    base__SetDvarIfUninitialized( "UnitSeparatorChar", "" );

    if ( GetDvarInt( level.commonKeys.enabled ) != 1 )
    {
        return;
    }

    // start long running tasks
    thread base_MonitorBus();
}

// Runs on a thread of its own for each event, so that several can arrive at once
function base_ProcessEvent( event )
{
    base_LogDebug( "Processing Event " + event.type + "-" + event.subtype );

    eventHandler = level.eventCallbacks[event.type];

    if ( IsDefined( eventHandler ) )
    {
        if ( IsDefined( event.entity ) )
        {
            event.entity [[eventHandler]]( event );
        }
        else
        {
            [[eventHandler]]( event );
        }
    }

    // the player may have left while the handler ran
    if ( IsDefined( event.entity ) )
    {
        base_LogDebug( "Notify client for " + event.type );
        event.entity notify( event.type, event );
    }
    else
    {
        base_LogDebug( "Notify level for " + event.type );
        level notify( event.type, event );
    }
}

//////////////////////////////////
// Helper Methods
//////////////////////////////////

function base_NotImplementedFunction( a, b, c, d, e, f )
{
    base_LogWarning( "Function not implemented" );
    if ( IsDefined ( a ) )
    {
        base_LogWarning( a );
    }
}

function base__SetDvarIfUninitialized( dvarName, dvarValue )
{
    [[level.overrideMethods[level.commonFunctions.setDvar]]]( dvarName, dvarValue );
}

function base__SetDvarIfEmpty( dvarName, dvarValue )
{
    if ( GetDvarString( dvarName ) == "" )
    {
        SetDvar( dvarName, dvarValue );
    }
}

function base__WaittillNotifyOrTimeout( _notify, timeout )
{
    self endon( _notify );
    wait ( timeout );
}

// zombies on World at War have no usable name
function base_PlayerName( player )
{
    if ( IsDefined( player.playername ) )
    {
        return player.playername;
    }

    return player.name;
}

// Answers whoever used the command. There is nobody to answer if it came from the web front
function base_Reply( event, message )
{
    base_LogDebug( "Reply: " + message );

    if ( IsDefined( event ) && IsDefined( event.origin ) && IsPlayer( event.origin ) )
    {
        event.origin IPrintLnBold( message );
    }
}

function base__GetAllPlayers()
{
    return level.players;
}

function base_GetAllPlayers()
{
    return [[level.overrideMethods[level.commonFunctions.getAllPlayers]]]();
}

function base__GetPlayerFromClientNum( clientNum )
{
    if ( clientNum < 0 )
    {
        return undefined;
    }

    players = base_GetAllPlayers();

    for ( i = 0; i < players.size; i++ )
    {
        if ( players[i] getEntityNumber() == clientNum )
        {
            return players[i];
        }
    }
    
    return undefined;
}

function base__GetInboundData( location )
{
    return GetDvarString( level.eventBus.inVar );
}

function base__GetOutboundData( location )
{
    return GetDvarString( level.eventBus.outVar );
}

function base__SetInboundData( location, data )
{
    return SetDvar( level.eventBus.inVar, data );
}

function base__SetOutboundData( location, data )
{
    return SetDvar( level.eventBus.outVar, data );
}

// Not every game can output to console or even game log.
// Adds a very basic logging system that every
// game specific script can extend.accumulate
// Logging to dvars used as example.
function base_InitializeLogger()
{
    level.logger._logger = [];
    base_RegisterLogger( &base_Log2Dvar );
    base_RegisterLogger( &base_Log2IngamePrint );
    level.logger.debug = &base_LogDebug;
    level.logger.error = &base_LogError;
    level.logger.warning = &base_LogWarning;
}

function base__Log( LogLevel, message )
{
    for( i = 0; i < level.logger._logger.size; i++ )
    {
        [[level.logger._logger[i]]]( LogLevel, GetSubStr( message, 0, 1000 ) );
    }
}

function base_LogDebug( message )
{
    if ( level.iw4madminIntegrationDebug )
    {
        base__Log( "debug", level.eventBus.gamename + ": " + message );
    }
}

function base_LogError( message )
{
    base__Log( "error", message );
}

function base_LogWarning( message )
{
    base__Log( "warning", message );
}

function base_Log2Dvar( LogLevel, message )
{
    switch ( LogLevel )
    {
        case "debug":
            SetDvar( "sv_iw4madmin_last_debug", message );
            break;
        case "error":
            SetDvar( "sv_iw4madmin_last_error", message );
            break;
        case "warning":
            SetDvar( "sv_iw4madmin_last_warning", message );
            break;
    }
}

function base_Log2IngamePrint( LogLevel, message )
{
    switch ( LogLevel )
    {
        case "debug":
            IPrintLn( "[DEBUG] " + message );
            break;
        case "error":
            IPrintLn( "[ERROR] " + message );
            break;
        case "warning":
            IPrintLn( "[WARN] " + message );
            break;
    }
}

function base_RegisterLogger( logger )
{
    level.logger._logger[level.logger._logger.size] = logger;
}

function base_RequestClientMeta( metaKey )
{
    getClientMetaEvent = base_BuildTextRequest( true, level.eventTypes.clientDataRequested, "Meta", self, metaKey );
    thread base_QueueEvent( getClientMetaEvent, level.eventTypes.clientDataRequested, self );
}

function base_RequestClientBasicData()
{
    getClientDataEvent = base_BuildTextRequest( true, level.eventTypes.clientDataRequested, "None", self, "" );
    thread base_QueueEvent( getClientDataEvent, level.eventTypes.clientDataRequested, self );
}

function base_IncrementClientMeta( metaKey, incrementValue, clientId )
{
    base_SetClientMeta( metaKey, incrementValue, clientId, "increment" );
}

function base_DecrementClientMeta( metaKey, decrementValue, clientId )
{
    base_SetClientMeta( metaKey, decrementValue, clientId, "decrement" );
}

function base_SetClientMeta( metaKey, metaValue, clientId, direction )
{
    data = [];
    data["key"] = metaKey;
    data["value"] = metaValue;
    clientNumber = -1;

    if ( IsDefined ( clientId ) )
    {
        data["clientId"] = clientId;
        clientNumber = -1;
    }

    if ( IsDefined( direction ) )
    {
        data["direction"] = direction;
    }

    if ( IsPlayer( self ) )
    {
        clientNumber = self getEntityNumber();
    }

    setClientMetaEvent = base_BuildEventRequest( true, level.eventTypes.setClientDataRequested, "Meta", clientNumber, data );
    thread base_QueueEvent( setClientMetaEvent, level.eventTypes.setClientDataRequested, self );
}

function base_BuildEventRequest( responseExpected, eventType, eventSubtype, entOrId, data )
{
    if ( !IsDefined( data ) )
    {
        data = "";
    }
    else
    {
        data = base_BuildDataString( data );
    }

    return base_BuildTextRequest( responseExpected, eventType, eventSubtype, entOrId, data );
}

function base_BuildTextRequest( responseExpected, eventType, eventSubtype, entOrId, text )
{
    if ( !IsDefined( eventSubtype ) )
    {
        eventSubtype = "None";
    }

    if ( !IsDefined( entOrId ) )
    {
        entOrId = "-1";
    }

    if ( IsPlayer( entOrId ) )
    {
        entOrId = entOrId getEntityNumber();
    }

    request = "0";

    if ( responseExpected )
    {
        request = "1";
    }

    groupSeparator = GetSubStr( GetDvarString( "GroupSeparatorChar" ), 0, 1 );
    return request + groupSeparator + eventType + groupSeparator + eventSubtype + groupSeparator + entOrId + groupSeparator + text;
}

function base_MonitorBus()
{
    level endon( level.eventTypes.gameEnd );

    level.eventBus.inLocation = level.eventBus.inVar + "_" + GetDvarString( "net_port" );
    level.eventBus.outLocation = level.eventBus.outVar + "_" + GetDvarString( "net_port" );

    [[level.overrideMethods[level.commonFunctions.SetInboundData]]]( level.eventBus.inLocation, "" );
    [[level.overrideMethods[level.commonFunctions.SetOutboundData]]]( level.eventBus.outLocation, "" );

    for( ;; )
    {
        wait ( 0.05 );

        // check to see if IW4MAdmin is ready to receive more data
        inVal = [[level.busMethods[level.commonFunctions.getInboundData]]]( level.eventBus.inLocation );

        if ( !IsDefined( inVal ) || inVal == "" )
        {
            level notify( "bus_ready" );
        }

        // dvars and files hold one event, but messages can wait in line
        for ( i = 0; i < 20; i++ )
        {
            eventString = [[level.busMethods[level.commonFunctions.getOutboundData]]]( level.eventBus.outLocation );

            if ( !IsDefined( eventString ) || eventString == "" )
            {
                break;
            }

            base_LogDebug( "-> " + eventString );

            [[level.busMethods[level.commonFunctions.SetOutboundData]]]( level.eventBus.outLocation, "" );

            groupSeparator = GetSubStr( GetDvarString( "GroupSeparatorChar" ), 0, 1 );
            base_NotifyEvent( strtok( eventString, groupSeparator ) );
        }
    }
}

function base_QueueEvent( request, eventType, notifyEntity )
{
    level endon( level.eventTypes.gameEnd );

    start = GetTime();
    maxWait = level.eventBus.timeout * 1000; // 30 seconds
    timedOut = "";

    while ( [[level.busMethods[level.commonFunctions.getInboundData]]]( level.eventBus.inLocation ) != "" && ( GetTime() - start ) < maxWait )
    {
        level [[level.overrideMethods[level.commonFunctions.waittillNotifyOrTimeout]]]( "bus_ready", 1 );
        
        if ( [[level.busMethods[level.commonFunctions.getInboundData]]]( level.eventBus.inLocation ) != "" )
        {
            base_LogDebug( "A request is already in progress..." );
            timedOut = "set";
            continue;
        }

        timedOut = "unset";
    }

    if ( timedOut == "set" )
    {
        base_LogDebug( "Timed out waiting for response..." );
        
        if ( IsDefined( notifyEntity ) )
        {
            notifyEntity base_NotifyClientEventTimeout( eventType );
        }
        
        [[level.busMethods[level.commonFunctions.SetInboundData]]]( level.eventBus.inLocation, "" );

        return;
    }

    base_LogDebug( "<- " + request );

    [[level.busMethods[level.commonFunctions.setInboundData]]]( level.eventBus.inLocation, request );
}

function base_ParseDataString( data )
{
    if ( !IsDefined( data ) )
    {
        base_LogDebug( "No data to parse" );
        return [];
    }

    dataParts = strtok( data, GetSubStr( GetDvarString( "RecordSeparatorChar" ), 0, 1 ) );
    dict = [];

    for ( i = 0; i < dataParts.size; i++ )
    {
        part = dataParts[i];
        splitPart = strtok( part, GetSubStr( GetDvarString( "UnitSeparatorChar" ), 0, 1 ) );
        key = splitPart[0];
        value = splitPart[1];
        dict[key] = value;
        dict[i] = key;
    }

    return dict;
}

function base_BuildDataString( data )
{
    if ( IsString( data ) )
    {
        return data;
    }

    dataString = "";
    keys = GetArrayKeys( data );
    unitSeparator = GetSubStr( GetDvarString( "UnitSeparatorChar" ), 0, 1 );
    recordSeparator = GetSubStr( GetDvarString( "RecordSeparatorChar" ), 0, 1 );

    for ( i = 0; i < keys.size; i++ )
    {
        dataString = dataString + keys[i] + unitSeparator + data[keys[i]] + recordSeparator;
    }

    return dataString;
}

function base_NotifyClientEventTimeout( eventType )
{
    // todo: make this actual eventing
    if ( eventType == level.eventTypes.clientDataRequested )
    {
        self.pers["clientData"].state = level.eventBus.timeoutKey;
    }
}

function base_NotifyEvent( eventInfo )
{
    origin = [[level.overrideMethods[level.commonFunctions.getPlayerFromClientNum]]]( int( eventInfo[3] ) );
    target = [[level.overrideMethods[level.commonFunctions.getPlayerFromClientNum]]]( int( eventInfo[4] ) );

    event = spawnstruct();
    event.type = eventInfo[1];
    event.subtype = eventInfo[2];
    event.data = base_ParseDataString( eventInfo[5] );
    event.origin = origin;
    event.target = target;

    if ( int( eventInfo[3] ) != -1 && !IsDefined( origin ) )
    {
        base_LogDebug( "origin is null but the slot id is " + int( eventInfo[3] ) );
    }
    if ( int( eventInfo[4] ) != -1 && !IsDefined( target ) )
    {
        base_LogDebug( "target is null but the slot id is " + int( eventInfo[4] ) );
    }

    client = event.origin;

    if ( !IsDefined( client ) )
    {
        client = event.target;
    }

    event.entity = client;
    level notify( level.eventTypes.eventAvailable, event );
    thread base_ProcessEvent( event );
}

function base_AddClientCommand( commandName, shouldRunAsTarget, callback, shouldOverwrite )
{
    if ( IsDefined( level.clientCommandCallbacks[commandName] ) && IsDefined( shouldOverwrite ) && !shouldOverwrite ) 
    {
        return;
    }

    level.clientCommandCallbacks[commandName] = callback;
    level.clientCommandRusAsTarget[commandName] = shouldRunAsTarget == true; //might speed up things later in case someone gives us a string or number instead of a boolean
}

//////////////////////////////////
// Event Handlers
/////////////////////////////////

function base_OnClientDataReceived( event )
{
    clientData = self.pers[level.clientDataKey];

    if ( event.subtype == "Fail" ) 
    {
        base_LogDebug( "Received fail response" );
        clientData.state = level.eventBus.failKey;
        return;
    }

    if ( event.subtype == "Meta" )
    {
        if ( !IsDefined( clientData.meta ) )
        {
            clientData.meta = [];
        }

        metaKey = event.data[0];
        clientData.meta[metaKey] = event.data[metaKey];

 	    base_LogDebug( "Meta Key=" + base_CoerceUndefined( metaKey ) + ", Meta Value=" + base_CoerceUndefined( event.data[metaKey] ) );

        return;
    }

    clientData.permissionLevel = event.data["level"];
    clientData.clientId = event.data["clientId"];
    clientData.lastConnection = event.data["lastConnection"];
    clientData.tag = event.data["tag"];
    clientData.performance = event.data["performance"];
    clientData.state = "complete";
    self.persistentClientId = event.data["clientId"];
}

function base_OnExecuteCommand( event )
{
    command = level.clientCommandCallbacks[event.subtype];

    if ( !IsDefined( command ) )
    {
        base_LogDebug( "Unknown Client command->" +  event.subtype );
        base_Reply( event, "That command is not available in this game or mode" );
        return;
    }

    executionContextEntity = event.origin;

    if ( level.clientCommandRusAsTarget[event.subtype] ) 
    {
        executionContextEntity = event.target;

        if ( !IsDefined( executionContextEntity ) )
        {
            base_Reply( event, "That player is not in the game" );
            return;
        }
    }

    response = "";

    if ( IsDefined( executionContextEntity ) )
    {
        response = executionContextEntity thread [[command]]( event, event.data );
    }
    else
    {
        response = level thread [[command]]( event, event.data );
    }

    // A command that waits cannot return anything, and uses Reply instead
    if ( IsDefined( response ) && IsString( response ) && response != "" ) 
    {
        base_Reply( event, response );
    }
}

function base_OnSetClientDataCompleted( event )
{
    base_LogDebug( "Set Client Data -> subtype = " + base_CoerceUndefined( event.subType ) + ", status = " + base_CoerceUndefined( event.data["status"] ) );
}

function base_CoerceUndefined( object )
{
    if ( !IsDefined( object ) )
    {
        return "undefined";
    }

    return object;
}

function shared_Init()
{
    thread shared_Setup();
}

function shared_Setup()
{
    wait ( 0.05 );
    level endon( "game_ended" );
    
    level waittill( level.notifyTypes.integrationBootstrapInitialized );
    
    level.commonFunctions.changeTeam                        = "ChangeTeam";
    level.commonFunctions.getTeamCounts                     = "GetTeamCounts";
    level.commonFunctions.getMaxClients                     = "GetMaxClients";
    level.commonFunctions.getTeamBased                      = "GetTeamBased";
    level.commonFunctions.getClientTeam                     = "GetClientTeam";
    level.commonFunctions.getClientKillStreak               = "GetClientKillStreak";
    level.commonFunctions.backupRestoreClientKillStreakData = "BackupRestoreClientKillStreakData";
    level.commonFunctions.getTotalShotsFired                = "GetTotalShotsFired"; 
    level.commonFunctions.waitTillAnyTimeout                = "WaitTillAnyTimeout";
    level.commonFunctions.isBot                             = "IsBot";
    level.commonFunctions.getXuid                           = "GetXuid";
    
    // for _integration_commands
    level.commonFunctions.getWeapons         = "GetWeapons";
    level.commonFunctions.setInvulnerable    = "SetInvulnerable";
    level.commonFunctions.hurt               = "Hurt";
    level.commonFunctions.setThirdPerson     = "SetThirdPerson";
    level.commonFunctions.setNoClip          = "SetNoClip";
    level.commonFunctions.carryPlayer        = "CarryPlayer";
    level.commonFunctions.showAlert          = "ShowAlert";
    level.commonFunctions.givePerk           = "GivePerk";

    // most games work the same way, and the others bring their own
    level.overrideMethods[level.commonFunctions.changeTeam]                        = &shared__ChangeTeam;
    level.overrideMethods[level.commonFunctions.getTeamCounts]                     = &shared__GetTeamCounts;
    level.overrideMethods[level.commonFunctions.getTeamBased]                      = &shared__GetTeamBased;
    level.overrideMethods[level.commonFunctions.getMaxClients]                     = &shared__GetMaxClients;
    level.overrideMethods[level.commonFunctions.getClientTeam]                     = &shared__GetClientTeam;
    level.overrideMethods[level.commonFunctions.getClientKillStreak]               = &shared__GetClientKillStreak;
    level.overrideMethods[level.commonFunctions.backupRestoreClientKillStreakData] = &shared__BackupRestoreClientKillStreakData;
    level.overrideMethods[level.commonFunctions.waitTillAnyTimeout]                = &shared__WaitTillAnyTimeout;
    level.overrideMethods[level.commonFunctions.getXuid]                           = &base_NotImplementedFunction;
    level.overrideMethods[level.commonFunctions.isBot]                             = &base_NotImplementedFunction;
    
    // these can be overridden per game if needed
    level.commonKeys.team1         = "allies"; 
    level.commonKeys.team2         = "axis";
    level.commonKeys.teamSpectator = "spectator";
    level.commonKeys.autoBalance    = "sv_iw4madmin_autobalance";
    level.commonKeys.latencyProbe   = "sv_iw4madmin_latencyprobe";
    level.commonKeys.probe          = "sv_iw4madmin_probe";

    level.eventTypes.connect     = "connected";
    level.eventTypes.disconnect  = "disconnect";
    level.eventTypes.joinTeam    = "joined_team";
    level.eventTypes.joinSpec    = "joined_spectators";
    level.eventTypes.spawned	 = "spawned_player";
    level.eventTypes.gameEnd     = "game_ended";

    level.eventTypes.urlRequested             = "UrlRequested";
    level.eventTypes.urlRequestCompleted      = "UrlRequestCompleted";
    level.eventTypes.registerCommandRequested = "RegisterCommandRequested";
    level.eventTypes.getCommandsRequested     = "GetCommandsRequested";
    level.eventTypes.getBusModeRequested      = "GetBusModeRequested";

    level.eventCallbacks[level.eventTypes.urlRequestCompleted]  = &shared_OnUrlRequestCompletedCallback;
    level.eventCallbacks[level.eventTypes.getCommandsRequested] = &shared_OnCommandsRequestedCallback;
    level.eventCallbacks[level.eventTypes.getBusModeRequested]  = &shared_OnBusModeRequestedCallback;
    
    level.iw4madminIntegrationDefaultPerformance = 200;
    level.notifyEntities = [];
    level.customCommands = [];
    
    level notify( level.notifyTypes.sharedFunctionsInitialized );
    level waittill( level.notifyTypes.gameFunctionsInitialized );

    base__SetDvarIfUninitialized( level.commonKeys.latencyProbe, 1 );
    base__SetDvarIfUninitialized( level.commonKeys.probe, "" );
    thread shared_MonitorLatencyProbe();

    base__SetDvarIfUninitialized( level.commonKeys.autoBalance, 0 );

    if ( GetDvarInt( level.commonKeys.enabled ) != 1 )
    {
        return;
    }

    thread shared_OnPlayerConnect();
}

function shared_MonitorLatencyProbe()
{
    level endon( level.eventTypes.gameEnd );

    for ( ;; )
    {
        probeValue = GetDvarString( level.commonKeys.probe );
        if ( probeValue != "" )
        {
            LogPrint( "LatencyProbe;" + probeValue + "\n" );
            SetDvar( level.commonKeys.probe, "" );
        }
        wait( 0.05 );
    }
}

function shared__IsBot( player )
{
    return [[level.overrideMethods[level.commonFunctions.isBot]]]( player );
}

// Waits for one of the notifies, and returns its name, or that of a timeout
function shared__WaitTillAnyTimeout( timeOut, string1, string2, string3, string4, string5 )
{
    waiter = SpawnStruct();
    waiter thread shared_ForwardNotify( self, string1 );
    waiter thread shared_ForwardNotify( self, string2 );
    waiter thread shared_ForwardNotify( self, string3 );
    waiter thread shared_ForwardNotify( self, string4 );
    waiter thread shared_ForwardNotify( self, string5 );
    waiter thread shared_ForwardTimeout( timeOut );
    waiter waittill( "forwarded", result );
    return result;
}

function shared_ForwardNotify( entity, name )
{
    if ( !IsDefined( name ) )
    {
        return;
    }

    self endon( "forwarded" );
    entity waittill( name );
    self notify( "forwarded", name );
}

function shared_ForwardTimeout( timeOut )
{
    self endon( "forwarded" );
    wait ( timeOut );
    self notify( "forwarded", level.eventBus.timeoutKey );
}

function shared__ChangeTeam( team )
{
    switch ( team )
    {
        case "allies":
            self [[level.allies]]();
            break;

        case "axis":
            self [[level.axis]]();
            break;

        case "spectator":
            self [[level.spectator]]();
            break;
    }
}

function shared__GetTeamCounts()
{
    counts = [];
    counts["allies"] = 0;
    counts["axis"] = 0;

    players = base_GetAllPlayers();

    for ( i = 0; i < players.size; i++ )
    {
        team = players[i] [[level.overrideMethods[level.commonFunctions.getClientTeam]]]();

        if ( team == "allies" || team == "axis" )
        {
            counts[team]++;
        }
    }

    return counts;
}

function shared__GetTeamBased()
{
    return IsDefined( level.teamBased ) && level.teamBased;
}

function shared__GetMaxClients()
{
    return GetDvarInt( "sv_maxclients" );
}

function shared__GetClientTeam()
{
    if ( IsDefined( self.pers["team"] ) && ( self.pers["team"] == "allies" || self.pers["team"] == "axis" ) )
    {
        return self.pers["team"];
    }

    return "none";
}

function shared__GetClientKillStreak()
{
    if ( IsDefined( self.pers["cur_kill_streak"] ) )
    {
        return int( self.pers["cur_kill_streak"] );
    }

    return 0;
}

function shared__BackupRestoreClientKillStreakData( restore )
{
    if ( !restore )
    {
        self.pers["killstreak_backup"] = self.pers["cur_kill_streak"];
    }
    else if ( IsDefined( self.pers["killstreak_backup"] ) )
    {
        self.pers["cur_kill_streak"] = self.pers["killstreak_backup"];
    }
}

function shared_OnPlayerConnect()
{
    level endon( level.eventTypes.gameEnd );

    for ( ;; )
    {
        level waittill( level.eventTypes.connect, player );
        
        if ( shared__IsBot( player ) ) 
        {
            // we don't want to track bots
            continue;
        }

        if ( !IsDefined( player.pers[level.clientDataKey] ) )
        {
            player.pers[level.clientDataKey] = spawnstruct();
        }
        
        player thread shared_OnPlayerSpawned();
        player thread shared_OnPlayerJoinedTeam();
        player thread shared_OnPlayerJoinedSpectators();
        player thread shared_PlayerTrackingOnInterval();

        if ( GetDvarInt( level.commonKeys.autoBalance ) != 1 || ![[level.overrideMethods[level.commonFunctions.getTeamBased]]]() ) 
        {
            continue;
        }
        
        teamToJoin = player shared_GetTeamToJoin();
        player [[level.overrideMethods[level.commonFunctions.changeTeam]]]( teamToJoin );
        
        player thread shared_OnPlayerFirstSpawn();
        player thread shared_OnPlayerDisconnect();
    }
}

function shared_PlayerSpawnEvents()
{
    self endon( level.eventTypes.disconnect );

    clientData = self.pers[level.clientDataKey];
    
    // this gives IW4MAdmin some time to register the player before making the request;
    // although probably not necessary some users might have a slow database or poll rate
    wait ( 2 );

    if ( IsDefined( clientData.state ) && clientData.state == "complete" ) 
    {
        return;
    }
    
    self base_RequestClientBasicData();

    self waittill( level.eventTypes.clientDataReceived, clientEvent );

    if ( clientData.permissionLevel == "User" || clientData.permissionLevel == "Flagged" ) 
    {
        return;
    } 

    self IPrintLnBold( "Welcome, your level is ^5" + clientData.permissionLevel );
    wait( 2.0 );
    self IPrintLnBold( "You were last seen ^5" + clientData.lastConnection + " ago" );
}


function shared_PlayerTrackingOnInterval()
{
    self endon( level.eventTypes.disconnect );

    // Some games count the shots of a whole career, so only what comes on top counts. Kept between rounds
    if ( !IsDefined( self.pers["integrationShotCount"] ) )
    {
        self waittill( level.eventTypes.spawned );
        self.pers["integrationShotCount"] = shared_GetShotCount();
    }

    for ( ;; )
    {
        wait ( 120 );
        if ( IsAlive( self ) )
        {
            self shared_SaveTrackingMetrics();
        }
    }
}

function shared_GetShotCount()
{
    if ( !IsDefined( level.overrideMethods[level.commonFunctions.getTotalShotsFired] ) )
    {
        return 0;
    }

    count = self [[level.overrideMethods[level.commonFunctions.getTotalShotsFired]]]();

    if ( !IsDefined( count ) )
    {
        return 0;
    }

    return int( count );
}

function shared_SaveTrackingMetrics()
{
    if ( !IsDefined( self.persistentClientId ) )
    {
        return;
    }

    base_LogDebug( "Saving tracking metrics for " + self.persistentClientId );
    
    currentShotCount = shared_GetShotCount();
    change = currentShotCount - self.pers["integrationShotCount"];
    self.pers["integrationShotCount"] = currentShotCount;

    base_LogDebug( "Total Shots Fired increased by " + change );

    if ( change <= 0 )
    {
        return;
    }

    base_IncrementClientMeta( "TotalShotsFired", change, self.persistentClientId );
}

function shared_OnBusModeRequestedCallback( event )
{
    data = [];
    data["mode"] = GetDvarString( level.commonKeys.busMode );
    data["version"] = "3"; // of these scripts. IW4MAdmin goes by it if they do not know all of its commands
    data["directory"] = GetDvarString( level.commonKeys.busDir );
    data["inLocation"] = level.eventBus.inLocation;
    data["outLocation"] = level.eventBus.outLocation;

    base_LogDebug( "Bus mode requested" );

    busModeRequest = base_BuildEventRequest( false, level.eventTypes.getBusModeRequested, "", undefined, data );
    base_QueueEvent( busModeRequest, level.eventTypes.getBusModeRequested, undefined );

    base_LogDebug( "Bus mode updated" );

    if ( GetDvarString( level.commonKeys.busMode ) == "file" && GetDvarString( level.commonKeys.busDir ) != "" )
    {
        level.busMethods[level.commonFunctions.getInboundData]  = level.overrideMethods[level.commonFunctions.getInboundData]; 
        level.busMethods[level.commonFunctions.getOutboundData] = level.overrideMethods[level.commonFunctions.getOutboundData];
        level.busMethods[level.commonFunctions.setInboundData]  = level.overrideMethods[level.commonFunctions.setInboundData]; 
        level.busMethods[level.commonFunctions.setOutboundData] = level.overrideMethods[level.commonFunctions.setOutboundData];
    }
}

// #region register script command

function shared_OnCommandsRequestedCallback( event )
{
    base_LogDebug( "Get commands requested" );
    thread shared_SendCommands( event.data["name"] );
}

function shared_SendCommands( commandName )
{
    level endon( level.eventTypes.gameEnd );

    for ( i = 0; i < level.customCommands.size; i++ )
    {
        data = level.customCommands[i];

        if ( IsDefined( commandName ) && commandName != data["name"] )
        {
            continue;        
        }

        base_LogDebug( "Sending custom command " + ( i + 1 ) + "/" + level.customCommands.size + ": " + data["name"] );
        commandRegisterRequest = base_BuildEventRequest( false, level.eventTypes.registerCommandRequested, "", undefined, data );
        // not threading here as there might be a lot of commands to register
        base_QueueEvent( commandRegisterRequest, level.eventTypes.registerCommandRequested, undefined );
    }
}

function shared_RegisterScriptCommandObject( command )
{
    shared_RegisterScriptCommand( command.eventKey, command.name, command.alias, command.description, command.minPermission, command.supportedGames, command.requiresTarget, command.handler );
}

function shared_RegisterScriptCommand( eventKey, name, alias, description, minPermission, supportedGames, requiresTarget, handler )
{
    if ( !IsDefined( eventKey ) )
    {
        base_LogError( "eventKey must be provided for script command" );
        return;
    }

    data = [];

    data["eventKey"] = eventKey;

    if ( IsDefined( name ) )
    {
        data["name"] = name;
    }
    else
    {
        base_LogError( "name must be provided for script command" );
        return;
    }

    if ( IsDefined( alias ) )
    {
        data["alias"] = alias;
    }

    if ( IsDefined( description ) )
    {
        data["description"] = description;
    }

    if ( IsDefined( minPermission ) )
    {
        data["minPermission"] = minPermission;
    }
    
    if ( IsDefined( supportedGames ) )
    {
        data["supportedGames"] = supportedGames;
    }

    data["requiresTarget"] = false;

    if ( IsDefined( requiresTarget ) )
    {
        data["requiresTarget"] = requiresTarget;
    }

    if ( IsDefined( handler ) )
    {
        level.clientCommandCallbacks[eventKey + "Execute"] = handler;
        level.clientCommandRusAsTarget[eventKey + "Execute"] = data["requiresTarget"];
    }
    else
    {
        base_LogWarning( "handler not defined for script command " + name );
    }

    level.customCommands[level.customCommands.size] = data;
}

// #end region

// #region web requests

function shared_RequestUrlObject( request )
{
    return shared_RequestUrl( request.url, request.method, request.body, request.headers, request );
}

function shared_RequestUrl( url, method, body, headers, webNotify )
{
    if ( !IsDefined( webNotify ) )
    {
        webNotify = SpawnStruct();
        webNotify.url = url;
        webNotify.method = method;
        webNotify.body = body;
        webNotify.headers = headers;
    }

    webNotify.index = shared_GetNextNotifyEntity();

    base_LogDebug( "next notify index is " + webNotify.index );
    level.notifyEntities[webNotify.index] = webNotify;

    data = [];
    data["url"] = webNotify.url;
    data["entity"] = webNotify.index;

    if ( IsDefined( method ) )
    {
        data["method"] = method;
    }

    if ( IsDefined( body ) )
    {
        data["body"] = body;
    }

    if ( IsDefined( headers ) )
    {
        headerString = "";

        keys = GetArrayKeys( headers );
        for ( i = 0; i < keys.size; i++ )
        {
            headerString = headerString + keys[i] + ":" + headers[keys[i]] + ",";
        }

        data["headers"] = headerString;
    }

    webNotifyEvent = base_BuildEventRequest( true, level.eventTypes.urlRequested, "", webNotify.index, data );
    thread base_QueueEvent( webNotifyEvent, level.eventTypes.urlRequested, webNotify );
    webNotify thread shared_WaitForUrlRequestComplete();

    return webNotify;
}

function shared_WaitForUrlRequestComplete()
{
    level endon( level.eventTypes.gameEnd );

    timeoutResult = self [[level.overrideMethods[level.commonFunctions.waitTillAnyTimeout]]]( 30, level.eventTypes.urlRequestCompleted );

    if ( timeoutResult == level.eventBus.timeoutKey )
    {
        base_LogWarning( "Request to " + self.url  + " timed out" );
        self notify ( level.eventTypes.urlRequestCompleted, "error" );
    }

    base_LogDebug( "Request to " + self.url  + " completed" );

    level.notifyEntities[self.index] = undefined;
}

function shared_OnUrlRequestCompletedCallback( event )
{
    if ( !IsDefined( event ) || !IsDefined( event.data ) )
    {
        base_LogWarning( "Incomplete data for url request callback. [1]" );
        return;
    }

    notifyEnt = event.data["entity"];
    response = event.data["response"];

    if ( !IsDefined( notifyEnt ) || !IsDefined( response ) )
    {
        base_LogWarning( "Incomplete data for url request callback. [2] " + base_CoerceUndefined( notifyEnt ) + " , " +  base_CoerceUndefined( response ) );
        return;
    }

    webNotify = level.notifyEntities[int( notifyEnt )];
    
    if ( !IsDefined( webNotify ) )
    {
        base_LogDebug( "Url request " + notifyEnt + " completed after its timeout" );
        return;
    }

    if ( !IsDefined( webNotify.response ) )
    {
        webNotify.response = response;
    }
    else
    {
        webNotify.response = webNotify.response + response;
    }

    if ( int( event.data["remaining"] ) != 0 ) 
    {
        base_LogDebug( "Additional data available for url request " + notifyEnt + " (" + event.data["remaining"] + " chunks remaining)" );
        return;
    }

    base_LogDebug( "Notifying " + notifyEnt + " that url request completed"  );
    webNotify notify( level.eventTypes.urlRequestCompleted, webNotify.response );
}

function shared_GetNextNotifyEntity()
{
    max = level.notifyEntities.size + 1;

    for ( i = 0; i < max; i++ )
    {
        if ( !IsDefined( level.notifyEntities[i] ) )
        {
            return i;
        }
    }

    return max;
}

// #end region

// #region team balance

function shared_OnPlayerDisconnect()
{
    level endon( level.eventTypes.gameEnd );
    self endon( "disconnect_logic_end" );

    for ( ;; )
    {
        self waittill( level.eventTypes.disconnect );
        base_LogDebug( "client is disconnecting" );

        shared_OnTeamSizeChanged();
        self notify( "disconnect_logic_end" );
    }
}

function shared_OnPlayerJoinedTeam()
{
    self endon( level.eventTypes.disconnect );

    for( ;; )
    {
        self waittill( level.eventTypes.joinTeam );

        wait( 0.25 ); 
        LogPrint( shared_GenerateJoinTeamString( false ) );

        if ( GetDvarInt( level.commonKeys.autoBalance ) != 1 )
        {
            continue;
        }

        if ( IsDefined( self.wasAutoBalanced ) && self.wasAutoBalanced )
        {
            self.wasAutoBalanced = false;
            continue;
        }
        
        newTeam = self [[level.overrideMethods[level.commonFunctions.getClientTeam]]]();
        base_LogDebug( self.name + " switched to " + newTeam );
        
        if ( newTeam != level.commonKeys.team1 && newTeam != level.commonKeys.team2 )
        {
            shared_OnTeamSizeChanged();
            base_LogDebug( "not force balancing " + self.name + " because they switched to spec" );
            continue;
        }
        
        properTeam = self shared_GetTeamToJoin();
        if ( newTeam != properTeam )
        {
            self [[level.overrideMethods[level.commonFunctions.backupRestoreClientKillStreakData]]]( false );
            self [[level.overrideMethods[level.commonFunctions.changeTeam]]]( properTeam );
            wait ( 0.1 );
            self [[level.overrideMethods[level.commonFunctions.backupRestoreClientKillStreakData]]]( true );
        } 		
    }
}

function shared_OnPlayerSpawned()
{
    self endon( level.eventTypes.disconnect );

    for ( ;; )
    {
        self waittill( level.eventTypes.spawned );
        self thread shared_PlayerSpawnEvents();
    }
}

function shared_OnPlayerJoinedSpectators()
{
    self endon( level.eventTypes.disconnect );

    for( ;; )
    {
        self waittill( level.eventTypes.joinSpec );
        LogPrint( shared_GenerateJoinTeamString( true ) );
    }
}

function shared_OnPlayerFirstSpawn()
{
    self endon( level.eventTypes.disconnect );
    timeoutResult = self [[level.overrideMethods[level.commonFunctions.waitTillAnyTimeout]]]( 30, level.eventTypes.spawned );

    if ( timeoutResult != level.eventBus.timeoutKey )
    {
       return;
    }

    base_LogDebug( "moving " + self.name + " to spectator because they did not spawn within expected duration" );
    self [[level.overrideMethods[level.commonFunctions.changeTeam]]]( level.commonKeys.teamSpectator );
}

function shared_OnTeamSizeChanged()
{
    players = base_GetAllPlayers();

    if ( players.size < 3 )
    {
        base_LogDebug( "not enough clients to autobalance" );
        return;
    }

    if ( !IsDefined( shared_GetSmallerTeam( 1 ) ) )
    {
        base_LogDebug( "teams are not unbalanced enough to auto balance" );
        return;
    }
    
    shared_SwapOneClient();
}

// Moves whoever fits best to the smaller team, and returns if there was somebody
function shared_SwapOneClient()
{
    toSwap = shared_FindClientToSwap();

    if ( !IsDefined( toSwap ) )
    {
        return false;
    }

    curentTeam = toSwap [[level.overrideMethods[level.commonFunctions.getClientTeam]]]();
    otherTeam = level.commonKeys.team1;

    if ( curentTeam == otherTeam ) 
    {
        otherTeam = level.commonKeys.team2;
    }

    toSwap.wasAutoBalanced = true;
    
    if ( !IsDefined( toSwap.autoBalanceCount ) )
    {
        toSwap.autoBalanceCount = 1;
    }
    else
    {
        toSwap.autoBalanceCount++;
    }

    toSwap [[level.overrideMethods[level.commonFunctions.backupRestoreClientKillStreakData]]]( false );
    base_LogDebug( "swapping " + toSwap.name + " from " + curentTeam + " to " + otherTeam );
    toSwap [[level.overrideMethods[level.commonFunctions.changeTeam]]]( otherTeam );
    wait ( 0.1 ); // give the killstreak on team switch clear event time to execute

    if ( IsDefined( toSwap ) )
    {
        toSwap [[level.overrideMethods[level.commonFunctions.backupRestoreClientKillStreakData]]]( true );
    }

    return true;
}

function shared_FindClientToSwap()
{
    smallerTeam = shared_GetSmallerTeam( 1 );
    teamPool = level.commonKeys.team1;

    if ( IsDefined( smallerTeam ) )
    {
        if ( smallerTeam == teamPool )
        {
            teamPool = level.commonKeys.team2;
        }
    }
    else
    {
        teamPerformances = shared_GetTeamPerformances();
        team1Perf = teamPerformances[level.commonKeys.team1];
        team2Perf = teamPerformances[level.commonKeys.team2];
        teamPool = level.commonKeys.team1;

        if ( team2Perf > team1Perf )
        {
            teamPool = level.commonKeys.team2;
        }
    }

    client = shared_GetBestSwapCandidate( teamPool );

    if ( !IsDefined( client ) )
    {
        base_LogDebug( "could not find candidate to swap teams" );
    }
    else
    {
        base_LogDebug( "best candidate to swap teams is " + client.name );
    }

    return client;
}

function shared_GetBestSwapCandidate( team )
{
    candidates = [];
    maxClients = [[level.overrideMethods[level.commonFunctions.getMaxClients]]]();

    for ( i = 0; i < maxClients; i++ )
    {
        candidate = shared_GetClosestPerformanceClientForTeam( team, candidates );

        if ( !IsDefined( candidate ) )
        {
            break;
        }

        candidates[i] = candidate;
    }

    candidate = undefined;
    
    foundCandidate = false;
    for ( i = 0; i < maxClients; i++ )
    {
        if ( !IsDefined( candidates[i] ) )
        {
            continue;
        }

        candidate = candidates[i];
        candidateKillStreak = candidate [[level.overrideMethods[level.commonFunctions.getClientKillStreak]]]();

        base_LogDebug( "candidate killstreak is " + candidateKillStreak );
        
        if ( candidateKillStreak > 3 )
        {
            base_LogDebug( "skipping candidate selection for " + candidate.name + " because their kill streak is too high" );
            continue;
        }

        if ( IsDefined( candidate.autoBalanceCount ) && candidate.autoBalanceCount > 2 )
        {
            base_LogDebug( "skipping candidate selection for " + candidate.name + " they have been swapped too many times" );
            continue;
        }

        foundCandidate = true;
        break;
    }

    if ( foundCandidate )
    {
        return candidate;
    }

    return undefined;
}

function shared_GetClosestPerformanceClientForTeam( sourceTeam, excluded )
{
    if ( !IsDefined( excluded ) )
    {
        excluded = [];
    }

    otherTeam = level.commonKeys.team1;

    if ( sourceTeam == otherTeam ) 
    {
        otherTeam = level.commonKeys.team2;
    }

    teamPerformances = shared_GetTeamPerformances();
    players = base_GetAllPlayers();
    choice = undefined;
    closest = 9999999;

    for ( i = 0; i < players.size; i++ )
    {
        isExcluded = false;
        
        for ( j = 0; j < excluded.size; j++ )
        {
            if ( excluded[j] == players[i] )
            {
                isExcluded = true;
                break;
            }
        }

        if ( isExcluded )
        {
            continue;
        }

        if ( players[i] [[level.overrideMethods[level.commonFunctions.getClientTeam]]]() != sourceTeam )
        {
            continue;
        }

        clientPerformance = players[i] shared_GetClientPerformanceOrDefault();
        sourceTeamNewPerformance = teamPerformances[sourceTeam] - clientPerformance;
        otherTeamNewPerformance = teamPerformances[otherTeam] + clientPerformance;
        candidateValue = Abs( sourceTeamNewPerformance - otherTeamNewPerformance );

        base_LogDebug( "perf=" + clientPerformance + " candidateValue=" + candidateValue + " src=" + sourceTeamNewPerformance + " dst=" + otherTeamNewPerformance );

        if ( !IsDefined( choice ) )
        {
            choice = players[i];
            closest = candidateValue;
        } 

        else if ( candidateValue < closest )
        {
            base_LogDebug( candidateValue + " is the new best value " );
            choice = players[i];
            closest = candidateValue;
        }
    }

    if ( IsDefined( choice ) )
    {
        base_LogDebug( choice.name + " is the best candidate to swap" + " with closest=" + closest );
    }

    return choice;
}

function shared_GetTeamToJoin()
{
    smallerTeam = shared_GetSmallerTeam( 1 );

    if ( IsDefined( smallerTeam ) )
    {
        return smallerTeam;
    }
    
    teamPerformances = shared_GetTeamPerformances( self );
    
    if ( teamPerformances[level.commonKeys.team1] < teamPerformances[level.commonKeys.team2] )
    {
        base_LogDebug( "Team1 performance is lower, so selecting Team1" );
        return level.commonKeys.team1;
    }
    
    else
    {
        base_LogDebug( "Team2 performance is lower, so selecting Team2" );
        return level.commonKeys.team2;
    }
}

function shared_GetSmallerTeam( minDiff )
{
    teamCounts = [[level.overrideMethods[level.commonFunctions.getTeamCounts]]]();
    team1Count = teamCounts[level.commonKeys.team1];
    team2Count = teamCounts[level.commonKeys.team2];
    maxClients = [[level.overrideMethods[level.commonFunctions.getMaxClients]]]();

    if ( team1Count == team2Count )
    {
        return undefined;
    }
    
    if ( team2Count == maxClients / 2 )
    {
        base_LogDebug( "Team2 is full, so selecting Team1" );
        return level.commonKeys.team1;
    }
    
    if ( team1Count == maxClients / 2 )
    {
        base_LogDebug( "Team1 is full, so selecting Team2" );
        return level.commonKeys.team2;
    }
    
    sizeDiscrepancy = Abs( team1Count - team2Count );
    
    if ( sizeDiscrepancy > minDiff ) 
    {
        base_LogDebug( "Team size differs by more than 1" );
        
        if ( team1Count < team2Count )
        {
            base_LogDebug( "Team1 is smaller, so selecting Team1" );
            return level.commonKeys.team1;
        }
        
        else
        {
            base_LogDebug( "Team2 is smaller, so selecting Team2" );
            return level.commonKeys.team2;
        }
    }

    return undefined;
}

function shared_GetTeamPerformances( ignoredClient )
{
    players = base_GetAllPlayers();
    
    team1 = 0;
    team2 = 0;
    
    for ( i = 0; i < players.size; i++ )
    {
        if ( IsDefined( ignoredClient ) && players[i] == ignoredClient )
        {
            continue;
        }
        
        performance = players[i] shared_GetClientPerformanceOrDefault();
        clientTeam = players[i] [[level.overrideMethods[level.commonFunctions.getClientTeam]]]();
        
        if ( clientTeam == level.commonKeys.team1 )
        {
            team1 = team1 + performance;
        }
        else
        {
            team2 = team2 + performance;
        }
    }
    
    result = [];
    result[level.commonKeys.team1] = team1;
    result[level.commonKeys.team2] = team2;
    return result;
}

function shared_GetClientPerformanceOrDefault()
{
    clientData = self.pers[level.clientDataKey];
    performance = level.iw4madminIntegrationDefaultPerformance;
        
    if ( IsDefined( clientData ) && IsDefined( clientData.performance ) ) 
    {
        performance = int( clientData.performance );
    }

    return performance;
}

function shared_GenerateJoinTeamString( isSpectator )
{
    team = self.team;

    if ( IsDefined( self.joining_team ) )
    {
        team = self.joining_team;
    }
    else
    {
        if ( isSpectator || !IsDefined( team ) ) 
        {
            team = "spectator";
        }
    }

    guid = self [[level.overrideMethods[level.commonFunctions.getXuid]]]();

    if ( guid == "0" )
    {
        guid = self.guid;
    }

    if ( !IsDefined( guid ) || guid == "0" )
    {
        guid = "undefined";
    }

    return "JT;" + guid + ";" + self getEntityNumber() + ";" + team + ";" + self.name + "\n";
}

// #end region

/*********************************************************************************
 * The commands that work the same way in every game. What differs is in         *
 * level.overrideMethods, or replaced by the game's own script, which also adds  *
 * the commands that only that game has.                                         *
 *                                                                               *
 * Every command gets the event, with event.origin as who used it, and its data. *
 * self is that player, or the target if it was added to run as the target.      *
 *********************************************************************************/

function commands_Init()
{
    thread commands_Setup();
}

function commands_Setup()
{
    level endon( "game_ended" );

    level waittill( level.notifyTypes.sharedFunctionsInitialized );

    commands_SetDefault( level.commonFunctions.setInvulnerable, &commands__SetInvulnerable );
    commands_SetDefault( level.commonFunctions.hurt,            &commands__Hurt );
    commands_SetDefault( level.commonFunctions.setThirdPerson,  &commands__SetThirdPerson );
    commands_SetDefault( level.commonFunctions.setNoClip,       &commands__SetNoClip );
    commands_SetDefault( level.commonFunctions.showAlert,       &commands__ShowAlert );

    commands_AddDefaultCommand( "GiveWeapon",   true,  &commands_GiveWeaponImpl );
    commands_AddDefaultCommand( "TakeWeapons",  true,  &commands_TakeWeaponsImpl );
    commands_AddDefaultCommand( "GiveAmmo",     true,  &commands_GiveAmmoImpl );
    commands_AddDefaultCommand( "Heal",         true,  &commands_HealImpl );
    commands_AddDefaultCommand( "God",          true,  &commands_GodImpl );
    commands_AddDefaultCommand( "Hide",         false, &commands_HideImpl );
    commands_AddDefaultCommand( "NoClip",       false, &commands_NoClipImpl );
    commands_AddDefaultCommand( "LockControls", true,  &commands_LockControlsImpl );
    commands_AddDefaultCommand( "FreezeAll",    false, &commands_FreezeAllImpl );
    commands_AddDefaultCommand( "Slap",         true,  &commands_SlapImpl );
    commands_AddDefaultCommand( "SetSpeed",     true,  &commands_SetSpeedImpl );
    commands_AddDefaultCommand( "Kill",         true,  &commands_KillImpl );
    commands_AddDefaultCommand( "Alert",        true,  &commands_AlertImpl );
    commands_AddDefaultCommand( "Where",        true,  &commands_WhereImpl );
    commands_AddDefaultCommand( "Goto",         false, &commands_GotoImpl );
    commands_AddDefaultCommand( "PlayerToMe",   true,  &commands_PlayerToMeImpl );
    commands_AddDefaultCommand( "Return",       true,  &commands_ReturnImpl );

    // the game's own script has said by then which mode it is
    wait ( 0.05 );

    // these need teams, which only multiplayer has
    if ( !commands_IsZombies() )
    {
        commands_AddDefaultCommand( "SwitchTeams",  true,  &commands_SwitchTeamsImpl );
        commands_AddDefaultCommand( "SetSpectator", true,  &commands_SetSpectatorImpl );
        commands_AddDefaultCommand( "Spectate",     false, &commands_SpectateImpl );
        commands_AddDefaultCommand( "BalanceTeams", false, &commands_BalanceTeamsImpl );
        commands_AddDefaultCommand( "EndRound",     false, &commands_EndRoundImpl );
    }

    if ( GetDvarInt( level.commonKeys.enabled ) == 1 )
    {
        thread commands_OnPlayerConnect();
    }
}

function commands_SetDefault( name, method )
{
    if ( !IsDefined( level.overrideMethods[name] ) )
    {
        level.overrideMethods[name] = method;
    }
}

function commands_AddDefaultCommand( name, shouldRunAsTarget, callback )
{
    base_AddClientCommand( name, shouldRunAsTarget, callback, false );
}

function commands_IsZombies()
{
    return level.eventTypes.gameEnd == "end_game";
}

//////////////////////////////////
// What is switched on for a player
/////////////////////////////////

function commands_OnPlayerConnect()
{
    level endon( level.eventTypes.gameEnd );

    for ( ;; )
    {
        level waittill( level.eventTypes.connect, player );
        player thread commands_OnPlayerSpawned();
    }
}

function commands_OnPlayerSpawned()
{
    self endon( level.eventTypes.disconnect );

    for ( ;; )
    {
        self waittill( level.eventTypes.spawned );
        self thread commands_RestoreAfterSpawn();
    }
}

// A new life starts without them, but controls stay locked until an admin unlocks them
function commands_RestoreAfterSpawn()
{
    self endon( level.eventTypes.disconnect );
    self endon( "death" );

    wait ( 0.1 );

    state = self commands_StateOf();
    
    if ( state.isNoClipped )
    {
        self commands_ApplyNoClip( false );
    }

    if ( state.isHidden )
    {
        self commands_ApplyHidden( false );
    }

    state.isGod = false;

    if ( state.isInvulnerable )
    {
        state.isInvulnerable = false;
        self [[level.overrideMethods[level.commonFunctions.setInvulnerable]]]( false );
    }

    self commands_UpdateInvulnerable();

    if ( state.isLocked )
    {
        self FreezeControls( true );
    }
}

function commands_StateOf()
{
    if ( !IsDefined( self.integrationState ) )
    {
        state = SpawnStruct();
        state.isGod = false;
        state.isHidden = false;
        state.isIgnored = false;
        state.isNoClipped = false;
        state.isLocked = false;
        state.isInvulnerable = false;
        self.integrationState = state;
    }

    return self.integrationState;
}

// Several commands protect a player, and one that ends must not take it from the others
function commands_UpdateInvulnerable()
{
    state = self commands_StateOf();
    shouldBe = state.isGod || state.isHidden || state.isNoClipped || state.isLocked;

    if ( shouldBe == state.isInvulnerable )
    {
        return;
    }

    state.isInvulnerable = shouldBe;
    self [[level.overrideMethods[level.commonFunctions.setInvulnerable]]]( shouldBe );
}

function commands_ApplyHidden( isHidden )
{
    state = self commands_StateOf();
    state.isHidden = isHidden;
    self commands_UpdateVisible();
    self commands_UpdateInvulnerable();
}

function commands_ApplyNoClip( isNoClipped )
{
    state = self commands_StateOf();
    state.isNoClipped = isNoClipped;
    self [[level.overrideMethods[level.commonFunctions.setNoClip]]]( isNoClipped );
    self commands_UpdateVisible();
    self commands_UpdateInvulnerable();
}

function commands_UpdateVisible()
{
    state = self commands_StateOf();
    isHidden = state.isHidden || state.isNoClipped;

    if ( isHidden )
    {
        self Hide();
    }
    else
    {
        self Show();
    }

    self [[level.overrideMethods[level.commonFunctions.setThirdPerson]]]( isHidden );

    // zombies would still find somebody they cannot see
    if ( state.isIgnored != isHidden && IsDefined( level.integrationZombies ) && IsDefined( level.integrationZombies.setIgnored ) )
    {
        state.isIgnored = isHidden;
        self [[level.integrationZombies.setIgnored]]( isHidden );
    }
}

//////////////////////////////////
// What a game can replace
/////////////////////////////////

// for games without a function for it
function commands__SetInvulnerable( isInvulnerable )
{
    if ( isInvulnerable )
    {
        self.integrationMaxHealth = self.maxhealth;
        self.maxhealth = 99999;
    }
    else if ( IsDefined( self.integrationMaxHealth ) )
    {
        self.maxhealth = self.integrationMaxHealth;
    }

    self.health = self.maxhealth;
}

function commands__Hurt( damage )
{
    if ( damage >= self.health )
    {
        self Suicide();
        return;
    }

    self.health = self.health - damage;
}

function commands__SetThirdPerson( isThirdPerson )
{
    // the game's own is used
}

function commands__ShowAlert( title, message )
{
    self IPrintLnBold( "^1" + title + ": ^7" + message );
}

// Few games let a player fly, so they ride on something invisible that goes where they look
function commands__SetNoClip( isNoClipped )
{
    self notify( "integration_noclip" );

    if ( isNoClipped )
    {
        self thread commands_FlyAround();
    }
}

function commands_FlyAround()
{
    // the games do not all have the same functions for it
    carrier = self [[level.overrideMethods[level.commonFunctions.carryPlayer]]]();
    self DisableWeapons();
    self IPrintLn( "Hold ^3fire^7 to fly, ^3melee^7 as well to go faster, or ^3grenade^7 to go back" );

    self thread commands_FlyWithCarrier( carrier );
    self shared__WaitTillAnyTimeout( 86400, "integration_noclip", "death", "disconnect" );

    // the player may have left
    if ( IsDefined( self ) )
    {
        self Unlink();
        self EnableWeapons();
    }

    carrier notify( "stop_flying" );
    carrier Delete();
}

function commands_FlyWithCarrier( carrier )
{
    carrier endon( "stop_flying" );
    self endon( "disconnect" );
    self endon( "death" );

    for ( ;; )
    {
        speed = 0;

        if ( self AttackButtonPressed() )
        {
            speed = 40;
        }
        else if ( self FragButtonPressed() )
        {
            speed = -40;
        }

        if ( self MeleeButtonPressed() )
        {
            speed = speed * 3;
        }

        if ( speed != 0 )
        {
            forward = AnglesToForward( self GetPlayerAngles() );
            carrier MoveTo( carrier.origin + ( forward[0] * speed, forward[1] * speed, forward[2] * speed ), 0.1 );
        }

        wait ( 0.05 );
    }
}

//////////////////////////////////
// Command Implementations
/////////////////////////////////

function commands_NameOf( player )
{
    return base_PlayerName( player );
}

// Tells whoever used the command, and the player it was used on, if that is somebody else
function commands_TellBoth( event, toOrigin, toTarget )
{
    base_Reply( event, toOrigin );

    if ( IsDefined( toTarget ) && ( !IsDefined( event.origin ) || self != event.origin ) )
    {
        self IPrintLnBold( toTarget );
    }
}

// Whoever uses it is told whose it is, if that is somebody else
function commands_TellToggled( event, name, isOn )
{
    message = name + " is " + commands_OnOff( isOn );

    if ( IsDefined( event.origin ) && self == event.origin )
    {
        base_Reply( event, message );
        return;
    }

    self commands_TellBoth( event, message + "^7 for " + commands_NameOf( self ), message );
}

// The player who was named, or else whoever used it. Versions of IW4MAdmin before 3.0 never name one here
function commands_GetNamedOrSelf( event )
{
    if ( IsDefined( event.target ) )
    {
        return event.target;
    }

    return self;
}

function commands_CheckAlive( event )
{
    if ( IsPlayer( self ) && IsAlive( self ) )
    {
        return true;
    }

    if ( IsPlayer( self ) && IsDefined( event.origin ) && self == event.origin )
    {
        base_Reply( event, "You are not alive" );
    }
    else if ( IsPlayer( self ) )
    {
        base_Reply( event, commands_NameOf( self ) + "^7 is not alive" );
    }

    return false;
}

function commands_OnOff( isOn )
{
    if ( isOn )
    {
        return "^2on";
    }

    return "^1off";
}

function commands_GiveWeaponImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    self GiveWeapon( data["weaponName"] );
    self SwitchToWeapon( data["weaponName"] );
    self commands_TellBoth( event, commands_NameOf( self ) + "^7 has been given ^5" + data["weaponName"], "You have been given a new weapon" );
}

function commands_TakeWeaponsImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    self TakeAllWeapons();
    self commands_TellBoth( event, "Took weapons from " + commands_NameOf( self ), "All your weapons have been taken" );
}

function commands_GiveAmmoImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    weapons = self [[level.overrideMethods[level.commonFunctions.getWeapons]]]();

    for ( i = 0; i < weapons.size; i++ )
    {
        self GiveMaxAmmo( weapons[i] );
    }

    self commands_TellBoth( event, "Refilled the ammo of " + commands_NameOf( self ), "Your ammo has been refilled" );
}

function commands_HealImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    self.health = self.maxhealth;
    self commands_TellBoth( event, "Healed " + commands_NameOf( self ), "You have been healed" );
}

function commands_GodImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    state = self commands_StateOf();
    state.isGod = !state.isGod;
    self commands_UpdateInvulnerable();
    self commands_TellToggled( event, "God mode", state.isGod );
}

function commands_HideImpl( event, data )
{
    player = self commands_GetNamedOrSelf( event );
    player commands_ToggleHidden( event );
}

function commands_ToggleHidden( event )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    state = self commands_StateOf();
    self commands_ApplyHidden( !state.isHidden );
    self commands_TellToggled( event, "Hide", state.isHidden );
}

function commands_NoClipImpl( event, data )
{
    player = self commands_GetNamedOrSelf( event );
    player commands_ToggleNoClip( event );
}

function commands_ToggleNoClip( event )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    state = self commands_StateOf();
    self commands_ApplyNoClip( !state.isNoClipped );
    self commands_TellToggled( event, "NoClip", state.isNoClipped );
}

function commands_LockControlsImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    state = self commands_StateOf();
    self commands_ApplyLocked( !state.isLocked );

    if ( state.isLocked )
    {
        self [[level.overrideMethods[level.commonFunctions.showAlert]]]( "Alert", "You have been frozen!" );
        self commands_TellBoth( event, commands_NameOf( self ) + "^7's controls are locked" );
    }
    else
    {
        self commands_TellBoth( event, commands_NameOf( self ) + "^7's controls are unlocked", "You can move again" );
    }
}

function commands_ApplyLocked( isLocked )
{
    state = self commands_StateOf();
    state.isLocked = isLocked;
    self FreezeControls( isLocked );
    self commands_UpdateInvulnerable();
}

// Everybody but whoever used it. Those who join later can move
function commands_FreezeAllImpl( event, data )
{
    if ( !IsDefined( level.integrationFrozen ) )
    {
        level.integrationFrozen = false;
    }

    level.integrationFrozen = !level.integrationFrozen;

    players = base_GetAllPlayers();

    for ( i = 0; i < players.size; i++ )
    {
        player = players[i];

        if ( IsDefined( event.origin ) && player == event.origin )
        {
            continue;
        }

        player commands_ApplyLocked( level.integrationFrozen );
    }

    base_Reply( event, "Freeze for everybody else is " + commands_OnOff( level.integrationFrozen ) );
}

function commands_SlapImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    damage = 0;

    if ( IsDefined( data["damage"] ) )
    {
        damage = int( data["damage"] );
    }

    self SetVelocity( ( RandomIntRange( -300, 300 ), RandomIntRange( -300, 300 ), 300 ) );

    if ( damage > 0 )
    {
        self [[level.overrideMethods[level.commonFunctions.hurt]]]( damage );
    }

    self commands_TellBoth( event, "Slapped " + commands_NameOf( self ), "You have been slapped" );
}

function commands_SetSpeedImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    percent = int( data["percent"] );
    self notify( "integration_speed" );
    self SetMoveSpeedScale( percent / 100 );

    // the game sets its own again when the weapon changes
    if ( percent != 100 )
    {
        self thread commands_KeepSpeed( percent / 100 );
    }

    self commands_TellBoth( event, "The speed of " + commands_NameOf( self ) + "^7 is ^5" + percent + " percent", "Your speed is now ^5" + percent + " percent" );
}

function commands_KeepSpeed( scale )
{
    self endon( level.eventTypes.disconnect );
    self endon( "integration_speed" );
    self endon( "death" );

    for ( ;; )
    {
        wait ( 0.25 );
        self SetMoveSpeedScale( scale );
    }
}

function commands_KillImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    // nothing kills a protected player
    state = self commands_StateOf();
    state.isGod = false;
    state.isHidden = false;
    state.isLocked = false;

    if ( state.isNoClipped )
    {
        self commands_ApplyNoClip( false );
    }

    self commands_UpdateInvulnerable();
    self Suicide();
    self commands_TellBoth( event, "You killed " + commands_NameOf( self ), "You were killed by an admin" );
}

function commands_AlertImpl( event, data )
{
    self [[level.overrideMethods[level.commonFunctions.showAlert]]]( data["alertType"], data["message"] );
    self commands_TellBoth( event, "Sent alert to " + commands_NameOf( self ) );
}

function commands_WhereImpl( event, data )
{
    base_Reply( event, commands_NameOf( self ) + "^7 is at ^5" + int( self.origin[0] ) + " " + int( self.origin[1] ) + " " + int( self.origin[2] ) );
}

function commands_GotoImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    if ( IsDefined( event.target ) )
    {
        if ( !IsAlive( event.target ) )
        {
            base_Reply( event, commands_NameOf( event.target ) + "^7 is not alive" );
            return;
        }

        self commands_MoveAndRemember( event.target.origin );
        base_Reply( event, "Moved to " + commands_NameOf( event.target ) );
        return;
    }

    if ( !IsDefined( data["x"] ) || !IsDefined( data["y"] ) || !IsDefined( data["z"] ) )
    {
        base_Reply( event, "That player is not in the game" );
        return;
    }

    self commands_MoveAndRemember( ( int( data["x"] ), int( data["y"] ), int( data["z"] ) ) );
    base_Reply( event, "Moved to " + data["x"] + " " + data["y"] + " " + data["z"] );
}

function commands_PlayerToMeImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    if ( !IsDefined( event.origin ) || !IsAlive( event.origin ) )
    {
        base_Reply( event, "You are not alive" );
        return;
    }

    self commands_MoveAndRemember( event.origin.origin );
    self commands_TellBoth( event, "Moved " + commands_NameOf( self ) + "^7 here", "You have been moved to " + commands_NameOf( event.origin ) );
}

function commands_ReturnImpl( event, data )
{
    if ( !self commands_CheckAlive( event ) )
    {
        return;
    }

    if ( !IsDefined( self.integrationReturn ) )
    {
        base_Reply( event, commands_NameOf( self ) + "^7 was not moved anywhere" );
        return;
    }

    self commands_MoveAndRemember( self.integrationReturn );
    self commands_TellBoth( event, "Moved " + commands_NameOf( self ) + "^7 back", "You have been moved back" );
}

// Where they were before can be returned to, so that returning twice goes back and forth
function commands_MoveAndRemember( position )
{
    self.integrationReturn = self.origin;
    self SetOrigin( position );
}

// Returns if it worked, as servers can forbid it
function commands_JoinTeam( team )
{
    if ( !IsDefined( self.pers["team"] ) || self.pers["team"] != team )
    {
        self [[level.overrideMethods[level.commonFunctions.changeTeam]]]( team );
        wait ( 0.05 );
    }

    return IsDefined( self.pers["team"] ) && self.pers["team"] == team;
}

function commands_SwitchTeamsImpl( event, data )
{
    team = "allies";

    if ( self [[level.overrideMethods[level.commonFunctions.getClientTeam]]]() == "allies" )
    {
        team = "axis";
    }

    self IPrintLnBold( "You are being team switched" );
    wait ( 2 );

    if ( !IsDefined( self ) )
    {
        return;
    }

    if ( !self commands_JoinTeam( team ) )
    {
        base_Reply( event, "The server does not let " + commands_NameOf( self ) + "^7 switch teams" );
        return;
    }

    base_Reply( event, commands_NameOf( self ) + "^7 switched to " + team );
}

function commands_SetSpectatorImpl( event, data )
{
    if ( IsDefined( self.pers["team"] ) && self.pers["team"] == "spectator" ) 
    {
        base_Reply( event, commands_NameOf( self ) + "^7 is already spectating" );
        return;
    }

    if ( !self commands_JoinTeam( "spectator" ) )
    {
        base_Reply( event, "The server does not let " + commands_NameOf( self ) + "^7 spectate" );
        return;
    }

    self commands_TellBoth( event, commands_NameOf( self ) + "^7 has been moved to spectator", "You have been moved to spectator" );
}

function commands_SpectateImpl( event, data )
{
    if ( !IsDefined( event.target ) || !IsPlayer( self ) || event.target == self )
    {
        base_Reply( event, "There is nobody to spectate" );
        return;
    }

    if ( !IsAlive( event.target ) )
    {
        base_Reply( event, commands_NameOf( event.target ) + "^7 is not alive" );
        return;
    }

    if ( !self commands_JoinTeam( "spectator" ) )
    {
        base_Reply( event, "The server does not let you spectate" );
        return;
    }

    wait ( 0.5 );

    if ( !IsDefined( self ) || !IsDefined( event.target ) )
    {
        return;
    }

    self AllowSpectateTeam( "allies", true );
    self AllowSpectateTeam( "axis", true );
    self AllowSpectateTeam( "none", true );
    self AllowSpectateTeam( "freelook", true );

    number = event.target GetEntityNumber();
    base_Reply( event, "Spectating " + commands_NameOf( event.target ) );

    // only until the view is there, so that the next player can be chosen as usual
    self.spectatorclient = number;
    self.forcespectatorclient = number;
    wait ( 1 );

    if ( IsDefined( self ) )
    {
        self.spectatorclient = -1;
        self.forcespectatorclient = -1;
    }
}

function commands_BalanceTeamsImpl( event, data )
{
    if ( ![[level.overrideMethods[level.commonFunctions.getTeamBased]]]() )
    {
        base_Reply( event, "There are no teams in this mode" );
        return;
    }

    if ( !IsDefined( shared_GetSmallerTeam( 1 ) ) )
    {
        base_Reply( event, "The teams are already balanced" );
        return;
    }

    moved = 0;

    while ( moved < 9 && IsDefined( shared_GetSmallerTeam( 1 ) ) )
    {
        if ( !shared_SwapOneClient() )
        {
            break;
        }

        moved++;
        wait ( 0.2 );
    }

    if ( moved == 0 )
    {
        base_Reply( event, "Nobody can be moved right now" );
        return;
    }

    base_Reply( event, "Moved ^5" + moved + "^7 to balance the teams" );
}

// As if its time was up, so a mode with rounds goes on with the next one
function commands_EndRoundImpl( event, data )
{
    if ( !IsDefined( level.onTimeLimit ) )
    {
        base_Reply( event, "This mode has no end to go to" );
        return;
    }

    base_Reply( event, "Ending the round" );
    level thread [[level.onTimeLimit]]();
}

/*********************************************************************************
 * The commands that only zombies has, for World at War, Black Ops and Black     *
 * Ops II. It does nothing in multiplayer.                                       *
 *                                                                               *
 * The maps do not all come with the same scripts, so a game's own script puts   *
 * the functions it found into level.integrationZombies. A command without its   *
 * function tells that it is not available.                                      *
 *********************************************************************************/

function zombies_Init()
{
    thread zombies_Setup();
}

function zombies_Setup()
{
    level endon( "end_game" );

    level waittill( level.notifyTypes.gameFunctionsInitialized );

    if ( !IsDefined( level.integrationZombies ) )
    {
        return;
    }

    zombies_AddZombiesCommand( "Revive",       true,  &zombies_ReviveImpl );
    zombies_AddZombiesCommand( "Respawn",      true,  &zombies_RespawnImpl );
    zombies_AddZombiesCommand( "GivePoints",   true,  &zombies_GivePointsImpl );
    zombies_AddZombiesCommand( "GivePerk",     true,  &zombies_GivePerkImpl );
    zombies_AddZombiesCommand( "SpawnPowerup", true,  &zombies_SpawnPowerupImpl );
    zombies_AddZombiesCommand( "TurnOnPower",  false, &zombies_TurnOnPowerImpl );
    zombies_AddZombiesCommand( "OpenDoors",    false, &zombies_OpenDoorsImpl );
    zombies_AddZombiesCommand( "SetRound",     false, &zombies_SetRoundImpl );
}

function zombies_AddZombiesCommand( name, shouldRunAsTarget, callback )
{
    base_AddClientCommand( name, shouldRunAsTarget, callback, false );
}

function zombies_NameOf( player )
{
    return base_PlayerName( player );
}

function zombies_ReplyTo( event, message )
{
    base_Reply( event, message );
}

function zombies_ReplyNotHere( event )
{
    zombies_ReplyTo( event, "That is not available on this map" );
}

// The game's functions want a player, even if the command came from the web front
function zombies_GetSomePlayer( event )
{
    if ( IsDefined( event.origin ) && IsPlayer( event.origin ) )
    {
        return event.origin;
    }

    if ( IsDefined( event.target ) )
    {
        return event.target;
    }

    players = base_GetAllPlayers();
    return players[0];
}

function zombies_ReviveImpl( event, data )
{
    if ( !IsDefined( level.integrationZombies.revive ) )
    {
        zombies_ReplyNotHere( event );
        return;
    }

    if ( !IsDefined( self.revivetrigger ) )
    {
        zombies_ReplyTo( event, zombies_NameOf( self ) + "^7 is not down" );
        return;
    }

    self thread [[level.integrationZombies.revive]]( zombies_GetSomePlayer( event ) );
    zombies_ReplyTo( event, "Revived " + zombies_NameOf( self ) );
}

function zombies_RespawnImpl( event, data )
{
    if ( self.sessionstate != "spectator" )
    {
        zombies_ReplyTo( event, zombies_NameOf( self ) + "^7 is not waiting to respawn" );
        return;
    }

    // the game sets it when it first lets somebody respawn after a round
    if ( !IsDefined( level.custom_spawnPlayer ) )
    {
        level.custom_spawnPlayer = level.integrationZombies.respawn;
    }

    if ( !IsDefined( level.custom_spawnPlayer ) )
    {
        zombies_ReplyNotHere( event );
        return;
    }

    self [[level.spawnPlayer]]();
    zombies_ReplyTo( event, "Respawned " + zombies_NameOf( self ) );
}

function zombies_GivePointsImpl( event, data )
{
    if ( !IsDefined( level.integrationZombies.addPoints ) )
    {
        zombies_ReplyNotHere( event );
        return;
    }

    points = int( data["points"] );

    if ( self.score + points < 0 )
    {
        points = 0 - self.score;
    }

    self [[level.integrationZombies.addPoints]]( points );

    if ( points < 0 )
    {
        zombies_ReplyTo( event, "Took ^5" + ( 0 - points ) + "^7 points from " + zombies_NameOf( self ) );
        return;
    }

    zombies_ReplyTo( event, "Gave ^5" + points + "^7 points to " + zombies_NameOf( self ) );
}

function zombies_GivePerkImpl( event, data )
{
    if ( !IsDefined( level.integrationZombies.givePerk ) )
    {
        zombies_ReplyNotHere( event );
        return;
    }

    if ( !IsAlive( self ) || IsDefined( self.revivetrigger ) )
    {
        zombies_ReplyTo( event, zombies_NameOf( self ) + "^7 is not alive" );
        return;
    }

    perk = zombies_GetPerk( data["perk"] );

    if ( !zombies_IsPerkOnMap( perk ) )
    {
        zombies_ReplyTo( event, "This map has no perk called ^5" + data["perk"] );
        return;
    }

    if ( self HasPerk( perk ) )
    {
        zombies_ReplyTo( event, zombies_NameOf( self ) + "^7 already has it" );
        return;
    }

    self thread [[level.integrationZombies.givePerk]]( perk );
    zombies_ReplyTo( event, "Gave ^5" + data["perk"] + "^7 to " + zombies_NameOf( self ) );
}

function zombies_GetPerk( name )
{
    switch ( ToLower( name ) )
    {
        case "jug":
        case "jugg":
        case "juggernog":
            return "specialty_armorvest";
        case "revive":
        case "quickrevive":
            return "specialty_quickrevive";
        case "speed":
        case "speedcola":
            return "specialty_fastreload";
        case "doubletap":
            return "specialty_rof";
        case "stamin":
        case "staminup":
            return "specialty_longersprint";
        case "phd":
        case "flopper":
            return "specialty_flakjacket";
        case "deadshot":
            return "specialty_deadshot";
        case "mulekick":
            return "specialty_additionalprimaryweapon";
    }

    return name;
}

function zombies_IsPerkOnMap( perk )
{
    machines = GetEntArray( "zombie_vending", "targetname" );

    for ( i = 0; i < machines.size; i++ )
    {
        if ( IsDefined( machines[i].script_noteworthy ) && machines[i].script_noteworthy == perk )
        {
            return true;
        }
    }

    // Origins has most of its perks in a machine that gives a random one
    if ( IsDefined( level._random_perk_machine_perk_list ) )
    {
        for ( i = 0; i < level._random_perk_machine_perk_list.size; i++ )
        {
            if ( level._random_perk_machine_perk_list[i] == perk )
            {
                return true;
            }
        }
    }

    return false;
}

function zombies_SpawnPowerupImpl( event, data )
{
    if ( !IsDefined( level.integrationZombies.dropPowerup ) || !IsDefined( level.zombie_powerups ) )
    {
        zombies_ReplyNotHere( event );
        return;
    }

    powerup = zombies_GetPowerup( data["powerup"] );

    if ( !IsDefined( level.zombie_powerups[powerup] ) )
    {
        names = GetArrayKeys( level.zombie_powerups );
        list = "";

        for ( i = 0; i < names.size; i++ )
        {
            list = list + " " + names[i];
        }

        zombies_ReplyTo( event, "This map has:^5" + list );
        return;
    }

    level thread [[level.integrationZombies.dropPowerup]]( powerup, self.origin );
    zombies_ReplyTo( event, "Dropped ^5" + powerup + "^7 at " + zombies_NameOf( self ) );
}

function zombies_GetPowerup( name )
{
    switch ( ToLower( name ) )
    {
        case "ammo":
        case "maxammo":
            return "full_ammo";
        case "instakill":
            return "insta_kill";
        case "doublepoints":
            return "double_points";
        case "firesale":
            return "fire_sale";
        case "deathmachine":
            return "minigun";
    }

    return name;
}

function zombies_TurnOnPowerImpl( event, data )
{
    if ( IsDefined( level.flag ) && IsDefined( level.flag["power_on"] ) && level.flag["power_on"] )
    {
        zombies_ReplyTo( event, "The power is already on" );
        return;
    }

    names = strtok( "use_elec_switch use_power_switch use_master_switch", " " );
    found = false;

    for ( i = 0; i < names.size; i++ )
    {
        switches = GetEntArray( names[i], "targetname" );

        for ( j = 0; j < switches.size; j++ )
        {
            switches[j] notify( "trigger", zombies_GetSomePlayer( event ) );
            found = true;
        }
    }

    if ( !found && IsDefined( level.integrationZombies.setFlag ) && IsDefined( level.flag ) && IsDefined( level.flag["power_on"] ) )
    {
        level [[level.integrationZombies.setFlag]]( "power_on" );
        found = true;
    }

    if ( !found )
    {
        zombies_ReplyNotHere( event );
        return;
    }

    zombies_ReplyTo( event, "Turned the power on" );
}

function zombies_OpenDoorsImpl( event, data )
{
    player = zombies_GetSomePlayer( event );
    before = player.score;

    // Doors on World at War only open for somebody who can pay and holds use
    if ( level.integrationZombies.doorsNeedUse )
    {
        zombies_ReplyTo( event, "Hold ^3use^7 to open all doors" );

        for ( i = 0; i < 100 && !player UseButtonPressed(); i++ )
        {
            wait ( 0.1 );

            if ( !IsDefined( player ) )
            {
                return;
            }
        }

        if ( !player UseButtonPressed() )
        {
            return;
        }

        player.score = 1000000;
    }

    SetDvar( "zombie_unlock_all", 1 );
    names = strtok( "zombie_door zombie_airlock_buy zombie_debris", " " );
    count = 0;

    for ( i = 0; i < names.size; i++ )
    {
        doors = GetEntArray( names[i], "targetname" );

        for ( j = 0; j < doors.size; j++ )
        {
            // others on the same door are gone once it is open
            if ( IsDefined( doors[j] ) )
            {
                doors[j] notify( "trigger", player );
                count++;
                wait ( 0.05 );
            }
        }
    }

    wait ( 1 );
    SetDvar( "zombie_unlock_all", 0 );

    if ( IsDefined( player ) && level.integrationZombies.doorsNeedUse )
    {
        player.score = before;
        player [[level.integrationZombies.addPoints]]( 0 );
    }

    if ( count == 0 )
    {
        zombies_ReplyTo( event, "There are no doors left to open" );
        return;
    }

    zombies_ReplyTo( event, "Opened the doors" );
}

function zombies_SetRoundImpl( event, data )
{
    round = int( data["round"] );

    if ( IsDefined( level.integrationZombies.gotoRound ) )
    {
        zombies_ReplyTo( event, "Going to round ^5" + round );
        [[level.integrationZombies.gotoRound]]( round );
        return;
    }

    if ( round < 1 || !IsDefined( level.round_number ) || !IsDefined( level.integrationZombies.getEnemies ) )
    {
        zombies_ReplyNotHere( event );
        return;
    }

    zombies_ReplyTo( event, "Going to round ^5" + round );

    level.zombie_total = 0;

    if ( IsDefined( level.integrationZombies.setHealth ) )
    {
        [[level.integrationZombies.setHealth]]( round );
    }

    // the game goes on to the next round when nobody is left of this one
    level.round_number = round - 1;
    level notify( "kill_round" );

    for ( i = 0; i < 30 && level.round_number == round - 1; i++ )
    {
        wait ( 1 );
        enemies = [[level.integrationZombies.getEnemies]]();

        for ( j = 0; j < enemies.size; j++ )
        {
            if ( IsDefined( enemies[j] ) && IsAlive( enemies[j] ) )
            {
                enemies[j] DoDamage( enemies[j].health + 666, enemies[j].origin );
            }
        }
    }
}

// What only Black Ops III has. make_t7.py puts it together with the shared scripts

function game_Init()
{
    thread game_Setup();
}

function game_Setup()
{
    level endon( "game_ended" );
    level endon( "end_game" );
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "T7";

    if ( SessionModeIsZombiesGame() )
    {
        level.eventTypes.gameEnd = "end_game";
    }

    level.overrideMethods[level.commonFunctions.getTotalShotsFired] = &game_GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.carryPlayer]        = &game_CarryPlayer;
    level.overrideMethods[level.commonFunctions.isBot]              = &game_IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]            = &game_GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getTeamBased]       = &game_GetTeamBased;
    level.overrideMethods[level.commonFunctions.changeTeam]         = &game_ChangeTeam;
    level.overrideMethods[level.commonFunctions.getWeapons]         = &game_GetWeapons;
    level.overrideMethods[level.commonFunctions.hurt]               = &game_Hurt;
    level.overrideMethods[level.commonFunctions.setInvulnerable]    = &game_SetInvulnerable;
    level.overrideMethods[level.commonFunctions.setThirdPerson]     = &game_SetThirdPerson;

    base_AddClientCommand( "GiveWeapon", true, &game_GiveWeaponImpl );

    // the scripts for one of the modes bring what only that has
    if ( IsDefined( level.integrationGiveKillstreak ) )
    {
        base_AddClientCommand( "GiveKillstreak", true, &game_GiveKillstreakImpl );
        base_AddClientCommand( "GivePerk",       true, &game_GivePerkImpl );
    }

    level notify( level.notifyTypes.gameFunctionsInitialized );
}

function game_GetTotalShotsFired()
{
    return self.pers["total_shots"];
}

// Ties the player to something that can move. Their view has to stay free, which LinkTo takes from them
function game_CarryPlayer()
{
    carrier = Spawn( "script_origin", self.origin );
    self PlayerLinkTo( carrier );
    return carrier;
}

function game_IsBotWrapper( client )
{
    return client IsTestClient();
}

function game_GetXuidWrapper()
{
    return self GetXuid();
}

function game_GetTeamBased()
{
    return !SessionModeIsZombiesGame() && IsDefined( level.teamBased ) && level.teamBased;
}

function game_ChangeTeam( team )
{
    if ( team == "spectator" )
    {
        self [[level.spectator]]();
        return;
    }

    self [[level.teammenu]]( team );
}

function game_GetWeapons()
{
    return self GetWeaponsList();
}

function game_Hurt( damage )
{
    self DoDamage( damage, self.origin );
}

function game_SetInvulnerable( isInvulnerable )
{
    if ( isInvulnerable )
    {
        self EnableInvulnerability();
    }
    else
    {
        self DisableInvulnerability();
    }
}

function game_SetThirdPerson( isThirdPerson )
{
    self SetClientThirdPerson( isThirdPerson );
}

function game_GiveWeaponImpl( event, data )
{
    weapon = GetWeapon( data["weaponName"] );

    if ( !IsAlive( self ) || weapon == level.weaponNone )
    {
        base_Reply( event, "That is not possible" );
        return;
    }

    self GiveWeapon( weapon );
    self SwitchToWeapon( weapon );
    base_Reply( event, self.name + "^7 has been given ^5" + data["weaponName"] );
}

function game_GivePerkImpl( event, data )
{
    self SetPerk( data["perk"] );
    base_Reply( event, "Gave ^5" + data["perk"] + "^7 to " + self.name );
}

function game_GiveKillstreakImpl( event, data )
{
    if ( !IsDefined( level.killstreaks[data["killstreak"]] ) )
    {
        base_Reply( event, "There is no killstreak called ^5" + data["killstreak"] );
        return;
    }

    self thread [[level.integrationGiveKillstreak]]( data["killstreak"], undefined, true, true );
    base_Reply( event, "Gave ^5" + data["killstreak"] + "^7 to " + self.name );
}
