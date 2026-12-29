Init()
{
    thread Setup();
}

Setup()
{
    level endon( "game_ended" );
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "IW5";

    scripts\_integration_base::RegisterLogger( ::Log2Console );

    level.overrideMethods[level.commonFunctions.getTotalShotsFired] = ::GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.isBot]              = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]            = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getWeapons]         = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.setInvulnerable]    = ::SetInvulnerable;
    level.overrideMethods[level.commonFunctions.setNoClip]          = ::SetNoClip;
    level.overrideMethods[level.commonFunctions.setThirdPerson]     = ::SetThirdPerson;
    level.overrideMethods[level.commonFunctions.showAlert]          = ::ShowAlert;

    scripts\_integration_base::AddClientCommand( "GivePerk",       true,  ::GivePerkImpl );
    scripts\_integration_base::AddClientCommand( "GiveKillstreak", true,  ::GiveKillstreakImpl );
    scripts\_integration_base::AddClientCommand( "SetVision",      false, ::SetVisionImpl );

    level notify( level.notifyTypes.gameFunctionsInitialized );
}

Log2Console( logLevel, message )
{
    Print( "[" + logLevel + "] " + message + "\n" );
}

GetTotalShotsFired()
{
    return maps\mp\_utility::getPlayerStat( "mostshotsfired" );
}

IsBotWrapper( client )
{
    return client IsTestClient(); 
}

GetXuidWrapper()
{
    return self GetXUID();
}

// The function only toggles, so it must not be called for what is already so. It does nothing without cheats
SetInvulnerable( isInvulnerable )
{
    SetDvar( "sv_cheats", 1 );
    self God();
    SetDvar( "sv_cheats", 0 );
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

SetThirdPerson( isThirdPerson )
{
    SetDvar( "sv_cheats", 1 );
    self SetClientDvar( "cg_thirdperson", int( isThirdPerson ) );
    SetDvar( "sv_cheats", 0 );
}

SetNoClip( isNoClipped )
{
    SetDvar( "sv_cheats", 1 );
    self Noclip();
    SetDvar( "sv_cheats", 0 );
}

ShowAlert( title, message )
{
    self thread maps\mp\gametypes\_hud_message::oldNotifyMessage( title, message, undefined, ( 1, 0, 0 ), "ui_mp_nukebomb_timer", 7.5 );
}

GivePerkImpl( event, data )
{
    self maps\mp\_utility::givePerk( data["perk"], false );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["perk"] + "^7 to " + self.name );
}

GiveKillstreakImpl( event, data )
{
    if ( !IsDefined( level.killstreakFuncs[data["killstreak"]] ) )
    {
        scripts\_integration_base::Reply( event, "There is no killstreak called ^5" + data["killstreak"] );
        return;
    }

    self thread maps\mp\killstreaks\_killstreaks::giveKillstreak( data["killstreak"], false, false, self );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["killstreak"] + "^7 to " + self.name );
}
