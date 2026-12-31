Init()
{
    thread Setup();
}

Setup()
{
    level endon( "game_ended" );
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "IW3";

    scripts\_integration_base::RegisterLogger( ::Log2Console );

    level.overrideMethods[level.commonFunctions.getTotalShotsFired] = ::GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.carryPlayer]        = ::CarryPlayer;
    level.overrideMethods[level.commonFunctions.isBot]              = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]            = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getWeapons]         = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.showAlert]          = ::ShowAlert;

    scripts\_integration_base::AddClientCommand( "GivePerk",       true,  ::GivePerkImpl );
    scripts\_integration_base::AddClientCommand( "GiveKillstreak", true,  ::GiveKillstreakImpl );

    level notify( level.notifyTypes.gameFunctionsInitialized );
}

Log2Console( logLevel, message )
{
    PrintLn( "[" + logLevel + "] " + message );
}

GetTotalShotsFired()
{
    return maps\mp\gametypes\_persistence::statGet( "total_shots" );
}

IsBotWrapper( client )
{
    return IsDefined( client.pers["isBot"] ) && client.pers["isBot"];
}

// Ties the player to something that can move
CarryPlayer()
{
    carrier = Spawn( "script_origin", self.origin );
    self LinkTo( carrier );
    return carrier;
}

GetXuidWrapper()
{
    return self GetGuid();
}

GetWeapons()
{
    return self GetWeaponsList();
}

ShowAlert( title, message )
{
    self thread maps\mp\gametypes\_hud_message::oldNotifyMessage( title, message, undefined, ( 1, 0, 0 ), "mp_killstreak_radar", 7.5 );
}

GivePerkImpl( event, data )
{
    self SetPerk( data["perk"] );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["perk"] + "^7 to " + self.name );
}

GiveKillstreakImpl( event, data )
{
    if ( !IsDefined( level.hardpointItems[data["killstreak"]] ) )
    {
        scripts\_integration_base::Reply( event, "There is no killstreak called ^5" + data["killstreak"] );
        return;
    }

    self thread maps\mp\gametypes\_hardpoints::giveHardpoint( data["killstreak"], 0 );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["killstreak"] + "^7 to " + self.name );
}
