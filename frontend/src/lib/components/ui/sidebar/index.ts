import { useSidebar } from './context.svelte.js';
import Footer from './sidebar-footer.svelte';
import Header from './sidebar-header.svelte';
import Inset from './sidebar-inset.svelte';
import MenuButton from './sidebar-menu-button.svelte';
import MenuItem from './sidebar-menu-item.svelte';
import Menu from './sidebar-menu.svelte';
import Provider from './sidebar-provider.svelte';
import Trigger from './sidebar-trigger.svelte';
import Root from './sidebar.svelte';

export {
  Footer,
  Header,
  Inset,
  Menu,
  MenuButton,
  MenuItem,
  Provider,
  Root,
  //
  Root as Sidebar,
  Footer as SidebarFooter,
  Header as SidebarHeader,
  Inset as SidebarInset,
  Menu as SidebarMenu,
  MenuButton as SidebarMenuButton,
  MenuItem as SidebarMenuItem,
  Provider as SidebarProvider,
  Trigger as SidebarTrigger,
  Trigger,
  useSidebar
};
