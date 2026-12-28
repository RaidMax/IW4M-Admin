/*
* What only multiplayer on Black Ops II has. It goes into the scripts\mp folder, as zombies cannot load it.
*/

Init()
{
    thread Setup();
}

Setup()
{
    level endon( "game_ended" );

    level waittill( level.notifyTypes.sharedFunctionsInitialized );
    scripts\_integration_base::AddClientCommand( "GiveKillstreak", true, ::GiveKillstreakImpl );
}

GiveKillstreakImpl( event, data )
{
    if ( !IsDefined( level.killstreaks[data["killstreak"]] ) )
    {
        scripts\_integration_base::Reply( event, "There is no killstreak called ^5" + data["killstreak"] );
        return;
    }

    self thread maps\mp\killstreaks\_killstreaks::giveKillstreak( data["killstreak"], undefined, true, true );
    scripts\_integration_base::Reply( event, "Gave ^5" + data["killstreak"] + "^7 to " + self.name );
}
