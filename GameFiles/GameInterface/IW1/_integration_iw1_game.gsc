// What only Call of Duty and United Offensive have. make_scripts.py puts it together with the shared scripts

Init()
{
    thread Setup();
}

Setup()
{
    waittillframeend;

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    level.eventBus.gamename = "IW1";
    level.eventTypes.gameEnd = "intermission";

    level.overrideMethods[level.commonFunctions.getAllPlayers]  = ::GetAllPlayers;
    level.overrideMethods[level.commonFunctions.isBot]          = ::IsBotWrapper;
    level.overrideMethods[level.commonFunctions.getXuid]        = ::GetXuidWrapper;
    level.overrideMethods[level.commonFunctions.getTeamBased]   = ::GetTeamBased;
    level.overrideMethods[level.commonFunctions.getWeapons]     = ::GetWeapons;
    level.overrideMethods[level.commonFunctions.carryPlayer]    = ::CarryPlayer;
    level.overrideMethods[level.commonFunctions.changeTeam]     = ::ChangeTeam;

    // the modes end in ways of their own
    scripts\_integration_base::AddClientCommand( "EndRound", false, ::EndRoundImpl );

    level notify( level.notifyTypes.gameFunctionsInitialized );
    thread WatchPlayers();
}

// Its scripts do not tell when somebody is there or in the game
WatchPlayers()
{
    level endon( level.eventTypes.gameEnd );

    for ( ;; )
    {
        wait ( 0.25 );
        players = GetAllPlayers();

        for ( i = 0; i < players.size; i++ )
        {
            player = players[i];

            if ( !IsDefined( player.pers ) || !IsDefined( player.sessionstate ) )
            {
                continue;
            }

            if ( !IsDefined( player.integrationPlaying ) )
            {
                player.integrationPlaying = false;
                level notify( level.eventTypes.connect, player );
                wait ( 0.05 );
            }

            if ( !IsDefined( player ) )
            {
                continue;
            }

            isPlaying = player.sessionstate == "playing";

            if ( isPlaying && !player.integrationPlaying )
            {
                player notify( level.eventTypes.spawned );
            }

            player.integrationPlaying = isPlaying;
        }
    }
}

// As if they had chosen it from the menu
ChangeTeam( team )
{
    self notify( "menuresponse", game["menu_team"], team );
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

// There is nothing to throw a player with, and a blow does not move them everywhere, so they are lifted and let go
Throw()
{
    if ( IsDefined( self.integrationState ) && self.integrationState.isNoClipped )
    {
        return;
    }

    self thread Lift();
}

Lift()
{
    // not through a ceiling
    top = BulletTrace( self.origin + ( 0, 0, 50 ), self.origin + ( 0, 0, 200 ), false, self );
    height = top["position"][2] - self.origin[2] - 80;

    if ( height < 10 )
    {
        return;
    }

    carrier = Spawn( "script_origin", self.origin );
    self LinkTo( carrier );
    carrier MoveTo( self.origin + ( 0, 0, height ), 0.25, 0, 0.15 );
    wait ( 0.25 );

    if ( IsDefined( self ) )
    {
        self Unlink();
    }

    carrier Delete();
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
    known[20] = "version";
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

// What the later games have for text

Split( text, separators )
{
    parts = [];
    part = "";

    for ( i = 0; i < text.size; i++ )
    {
        if ( text[i] != separators[0] )
        {
            part = part + text[i];
        }
        else if ( part != "" )
        {
            parts[parts.size] = part;
            part = "";
        }
    }

    if ( part != "" )
    {
        parts[parts.size] = part;
    }

    return parts;
}

Part( text, from, to )
{
    part = "";

    for ( i = from; i < to && i < text.size; i++ )
    {
        part = part + text[i];
    }

    return part;
}

// The scripts only ask for data that they made, which is not
IsText( value )
{
    return false;
}
