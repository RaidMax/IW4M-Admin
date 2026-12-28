// What only Call of Duty 2 has. make_scripts.py puts it together with the shared scripts

Init()
{
    thread Setup();
}

Setup()
{
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "IW2";
    level.eventTypes.gameEnd = "intermission";

    level.overrideMethods[level.commonFunctions.getAllPlayers]  = ::GetAllPlayers;
    level.overrideMethods[level.commonFunctions.isBot]          = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]        = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getTeamBased]   = ::GetTeamBased;
    level.overrideMethods[level.commonFunctions.getWeapons]     = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.carryPlayer]    = ::CarryPlayer;

    // the modes end in ways of their own
    scripts\_integration_base::AddClientCommand( "EndRound", false, ::EndRoundImpl );

    level notify( level.notifyTypes.gameFunctionsInitialized );
}

GetAllPlayers()
{
    return GetEntArray( "player", "classname" );
}

IsBotWrapper( client )
{
    return client GetGuid() == 0 && IsDefined( client.pers["isBot"] );
}

GetXuidWrapper()
{
    return "" + self GetGuid();
}

GetTeamBased()
{
    return GetDvar( "g_gametype" ) != "dm";
}

GetWeapons()
{
    weapons = [];
    weapons[0] = self GetWeaponSlotWeapon( "primary" );
    weapons[1] = self GetWeaponSlotWeapon( "primaryb" );
    held = [];

    for ( i = 0; i < weapons.size; i++ )
    {
        if ( weapons[i] != "none" )
        {
            held[held.size] = weapons[i];
        }
    }

    return held;
}

CarryPlayer()
{
    carrier = Spawn( "script_origin", self.origin );
    self LinkTo( carrier );
    return carrier;
}

EndRoundImpl( event, data )
{
    scripts\_integration_base::Reply( event, "Going to the next map" );
    wait ( 1 );
    ExitLevel( false );
}

// Only a blow throws a player. It is a strong one, so it must not be what they die of
Throw()
{
    health = self.health;
    self.health = 100000;
    self finishPlayerDamage( self, self, 300, 0, "MOD_PROJECTILE", "panzerfaust_mp", self.origin, ( RandomIntRange( -5, 6 ) / 10, RandomIntRange( -5, 6 ) / 10, 1 ), "none", 0 );
    self.health = health;
}

Positive( number )
{
    if ( number < 0 )
    {
        return 0 - number;
    }

    return number;
}

// There is no function that tells what an array has, so this goes through all that the scripts send
KeysOf( data )
{
    known = [];
    known[0] = "mode";
    known[1] = "directory";
    known[2] = "inLocation";
    known[3] = "outLocation";
    known[4] = "key";
    known[5] = "value";
    known[6] = "clientId";
    known[7] = "direction";
    known[8] = "eventKey";
    known[9] = "name";
    known[10] = "alias";
    known[11] = "description";
    known[12] = "minPermission";
    known[13] = "supportedGames";
    known[14] = "requiresTarget";
    known[15] = "url";
    known[16] = "entity";
    known[17] = "method";
    known[18] = "body";
    known[19] = "headers";
    keys = [];

    for ( i = 0; i < known.size; i++ )
    {
        if ( IsDefined( data[known[i]] ) )
        {
            keys[keys.size] = known[i];
        }
    }

    return keys;
}
