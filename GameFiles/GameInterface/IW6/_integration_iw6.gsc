Init()
{
    thread Setup();
}

Setup()
{
    level endon( "game_ended" );
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "IW6";

    scripts\_integration_base::RegisterLogger( ::Log2Console );

    level.overrideMethods[level.commonFunctions.getTotalShotsFired] = ::GetTotalShotsFired;
    level.overrideMethods[level.commonFunctions.carryPlayer]        = ::CarryPlayer;
    level.overrideMethods[level.commonFunctions.isBot]              = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]            = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getWeapons]         = ::GetWeapons;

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
    return IsBot( client ); 
}

// Ties the player to something that can move. Their view has to stay free, which LinkTo takes from them
CarryPlayer()
{
    carrier = Spawn( "script_origin", self.origin );
    self PlayerLinkTo( carrier );
    return carrier;
}

GetXuidWrapper()
{
    return self GetXUID();
}

GetWeapons()
{
    return self GetWeaponsListAll();
}
