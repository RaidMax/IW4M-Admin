#include common_scripts\iw4x_utility;

Init()
{
    thread Setup();
}

Setup()
{
    level endon( "game_ended" );
    waittillframeend;
    
    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "IW4";
    
    scripts\_integration_base::RegisterLogger( ::Log2Console );
    
    level.overrideMethods[level.commonFunctions.getTotalShotsFired]                = ::GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.isBot]                             = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]                           = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.backupRestoreClientKillStreakData] = ::BackupRestoreClientKillStreakData;
    level.overrideMethods[level.commonFunctions.getWeapons]                        = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.setInvulnerable]                   = ::SetInvulnerable;
    level.overrideMethods[level.commonFunctions.setNoClip]                         = ::SetNoClip;
    level.overrideMethods[level.commonFunctions.showAlert]                         = ::ShowAlert;

    level.overrideMethods[level.commonFunctions.getInboundData]  = ::GetInboundData;
    level.overrideMethods[level.commonFunctions.getOutboundData] = ::GetOutboundData;
    level.overrideMethods[level.commonFunctions.setInboundData]  = ::SetInboundData;
    level.overrideMethods[level.commonFunctions.setOutboundData] = ::SetOutboundData;

    RegisterClientCommands();
    
    level notify( level.notifyTypes.gameFunctionsInitialized );

    scripts\_integration_base::_SetDvarIfUninitialized( level.commonKeys.busdir, GetDvar( "fs_homepath" ) + "/userraw/" + "scriptdata" );
    
    if ( GetDvarInt( level.commonKeys.enabled ) != 1 )
    {
        return;
    }
    
    thread OnPlayerConnect();
}

OnPlayerConnect()
{
    level endon ( "game_ended" );

    for ( ;; )
    {
        level waittill( "connected", player );
        
        if ( player IsTestClient() ) 
        {
            // we don't want to track bots
            continue;
        }

        player thread SetPersistentData();
        player thread WaitForClientEvents();
    }
}

RegisterClientCommands()
{
    scripts\_integration_base::AddClientCommand( "GivePerk",       true,  ::GivePerkImpl );
    scripts\_integration_base::AddClientCommand( "GiveKillstreak", true,  ::GiveKillstreakImpl );
    scripts\_integration_base::AddClientCommand( "SetVision",      false, ::SetVisionImpl );
}

WaitForClientEvents()
{
    self endon( "disconnect" );
    
    // example of requesting a meta value
    lastServerMetaKey = "LastServerPlayed";
    // self scripts\_integration_base::RequestClientMeta( lastServerMetaKey );

    for ( ;; )
    {
        self waittill( level.eventTypes.eventAvailable, event );

	    scripts\_integration_base::LogDebug( "Received client event " + event.type );
        
        if ( event.type == level.eventTypes.clientDataReceived && event.data[0] == lastServerMetaKey )
        {
            clientData = self.pers[level.clientDataKey];
            lastServerPlayed = clientData.meta[lastServerMetaKey];
        }
    }
}

GetInboundData( location )
{
    return FileRead( location );
}

GetOutboundData( location )
{
    return FileRead( location );
}

SetInboundData( location, data )
{
    FileWrite( location, data, "write" );
}

SetOutboundData( location, data )
{
    FileWrite( location, data, "write" );
}

BackupRestoreClientKillStreakData( restore ) 
{
    if ( restore )
    {
        if ( !IsDefined( self.pers["killstreaks_backup"] ) )
        {
            return;
        }

        foreach ( index, streakStruct in self.pers["killstreaks_backup"] )
        {
		    self.pers["killstreaks"][index] =  self.pers["killstreaks_backup"][index];
        }
    }

    else if ( IsDefined( self.pers["killstreaks"] ) )
    {
        self.pers["killstreaks_backup"] = [];
        
        foreach ( index, streakStruct in self.pers["killstreaks"] )
        {
            self.pers["killstreaks_backup"][index] = self.pers["killstreaks"][index];
        }
    }
}

GetTotalShotsFired()
{
    return maps\mp\_utility::getPlayerStat( "mostshotsfired" );
}

Log2Console( logLevel, message ) 
{
    PrintConsole( "[" + logLevel + "] " + message + "\n" );
}

GetXuidWrapper()
{
    return self GetXUID();
}

IsBotWrapper( client )
{
    return client IsTestClient(); 
}

//////////////////////////////////
// GUID helpers
/////////////////////////////////

SetPersistentData() 
{
    self endon( "disconnect" );
    
    guidHigh = self GetPlayerData( "bests", "none" ); 
    guidLow = self GetPlayerData( "awards", "none" );
    persistentGuid = guidHigh + "," + guidLow;
    guidIsStored = guidHigh != 0 && guidLow != 0;
     
    if ( guidIsStored )
    {
        // give IW4MAdmin time to collect IP
        wait( 15 );
        scripts\_integration_base::LogDebug( "Uploading persistent guid " + persistentGuid );
        scripts\_integration_base::SetClientMeta( "PersistentClientGuid", persistentGuid );
        return;
    }
    
    guid = self SplitGuid();
    
    scripts\_integration_base::LogDebug( "Persisting client guid " + guidHigh + "," + guidLow );
    
    self SetPlayerData( "bests", "none", guid["high"] );
    self SetPlayerData( "awards", "none", guid["low"] );
}

SplitGuid()
{
    guid = self GetGuid();
    
    if ( isDefined( self.guid ) )
    {
        guid = self.guid;
    }
    
    firstPart = 0;
    secondPart = 0;
    stringLength = 17;
    firstPartExp = 0;
    secondPartExp = 0;
    
    for ( i = stringLength - 1; i > 0; i-- )
    {
        char = GetSubStr( guid, i - 1, i );
        if ( char == "" ) 
        {
            char = "0";
        }
        
        if ( i > stringLength / 2 )
        {
            value = GetIntForHexChar( char );
            power = Pow( 16, secondPartExp );
            secondPart = secondPart + ( value * power );
            secondPartExp++;
        }   
        else
        {
            value = GetIntForHexChar( char );
            power = Pow( 16, firstPartExp );
            firstPart = firstPart + ( value * power );
            firstPartExp++;
        }
    }
    
    split = [];
    split["low"] = int( secondPart );
    split["high"] = int( firstPart );

    return split;
}

Pow( num, exponent )
{
    result = 1;
    while( exponent != 0 )
    {
        result = result * num;
        exponent--;
    }
    
    return result;
}

GetIntForHexChar( char )
{
    char = ToLower( char );
    // generated by co-pilot because I can't be bothered to make it more "elegant"
    switch( char )
    {
        case "0":
            return 0;
        case "1":
            return 1;
        case "2":
            return 2;
        case "3":
            return 3;
        case "4":
            return 4;
        case "5":
            return 5;
        case "6":
            return 6;
        case "7":
            return 7;
        case "8":
            return 8;
        case "9":
            return 9;
        case "a":
            return 10;
        case "b":
            return 11;
        case "c":
            return 12;
        case "d":
            return 13;
        case "e":
            return 14;
        case "f":
            return 15;
        default:
            return 0;
    }
}

//////////////////////////////////
// Commands
/////////////////////////////////

// The function only toggles, so it must not be called for what is already so
SetInvulnerable( isInvulnerable )
{
    self God();
}

GetWeapons()
{
    return self GetWeaponsListAll();
}

SetVisionImpl( event, data )
{
    player = self scripts\_integration_commands::GetNamedOrSelf( event );

    player ThermalVisionOff();
    player VisionSetNakedForPlayer( GetDvar( "mapname" ), 0.5 );

    switch ( data["vision"] )
    {
        case "thermal":
            player VisionSetThermalForPlayer( "black_bw", 0 );
            player ThermalVisionOn();
            break;

        case "night":
            player VisionSetNakedForPlayer( "default_night_mp", 0.5 );
            break;
    }

    if ( IsDefined( event.origin ) && player == event.origin )
    {
        scripts\_integration_base::Reply( event, "Vision is ^5" + data["vision"] );
        return;
    }

    scripts\_integration_base::Reply( event, "Vision is ^5" + data["vision"] + "^7 for " + player.name );
}

SetNoClip( isNoClipped )
{
    if ( isNoClipped )
    {
        self.clientflags |= 1; // IW4x specific
    }
    else
    {
        self.clientflags &= ~1; // IW4x specific
    }
}

ShowAlert( title, message )
{
    self thread maps\mp\gametypes\_hud_message::oldNotifyMessage( title, message, "compass_waypoint_target", ( 1, 0, 0 ), "ui_mp_nukebomb_timer", 7.5 );
}

GivePerkImpl( event, data )
{
    self maps\mp\perks\_perks::givePerk( data["perk"] );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["perk"] + "^7 to " + self.name );
}

GiveKillstreakImpl( event, data )
{
    if ( !IsDefined( level.killstreakFuncs[data["killstreak"]] ) )
    {
        scripts\_integration_base::Reply( event, "There is no killstreak called ^5" + data["killstreak"] );
        return;
    }

    self thread maps\mp\killstreaks\_killstreaks::giveKillstreak( data["killstreak"], false );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["killstreak"] + "^7 to " + self.name );
}
