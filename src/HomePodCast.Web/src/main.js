import './app.css';
import { mount } from 'svelte';
import App from './App.svelte';
import { start } from './lib/host.js';

start();
mount(App, { target: document.getElementById('app') });
